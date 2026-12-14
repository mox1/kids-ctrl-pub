using KidsCtrl.Shared;
using Microsoft.Data.Sqlite;

namespace KidsCtrl.Server.Storage;

public sealed class DeviceRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public string? AgentVersion { get; set; }
    public OsInfo? Os { get; set; }
    public AgentStatus? Status { get; set; }
    public List<BrowserInfo>? Browsers { get; set; }
    public long AppliedRevision { get; set; }
    public DateTimeOffset? LastScan { get; set; }
    public DateTimeOffset? AlertsSeen { get; set; }
    // New rows always get these values explicitly. The schema's column defaults say the same.
    public PolicyMode Mode { get; set; } = PolicyDefaults.Mode;
    public RuleAction DefaultAction { get; set; } = PolicyDefaults.DefaultAction;
    public WebSettings Web { get; set; } = InitialPolicyBuilder.DefaultWeb();
    public YouTubeSettings YouTube { get; set; } = new();
    /// <summary>ID -> blocked, only where the parent's choice differs from the default.</summary>
    public Dictionary<string, bool> Utilities { get; set; } = new();
    /// <summary>The first scan arrived and the initial rules were created.</summary>
    public bool InitialPolicy { get; set; }
    /// <summary>Schedule fields only. Null = never set up.</summary>
    public DowntimeSettings? Downtime { get; set; }
    /// <summary>The parent's latest unlock, or lock. Null = none yet.</summary>
    public DowntimeUnlock? Unlock { get; set; }
    /// <summary>Categories only. Null = never set up.</summary>
    public LimitSettings? Limits { get; set; }
    /// <summary>Extra time for this PC's children on recent days.</summary>
    public List<ExtraTime> LimitExtra { get; set; } = new();
    /// <summary>Can have ended by now (<see cref="Policy.Off"/>). Null = on.</summary>
    public TurnedOff? Off { get; set; }
    /// <summary>Done once the PC runs that version. Null = never asked.</summary>
    public ClientUpdate? Update { get; set; }
    /// <summary>The last "Fix time zone!" press.</summary>
    public DateTimeOffset? TimeZoneFix { get; set; }
    /// <summary>See <see cref="Policy.InstallFirefoxAt"/>.</summary>
    public DateTimeOffset? InstallFirefoxAt { get; set; }
    /// <summary>The <see cref="KidsCtrl.Shared.SafetyDefaults.Version"/> whose rules this PC has (0 = none yet).</summary>
    public int SafetyDefaults { get; set; }
    /// <summary>Null = <see cref="LogSettings.Default"/>.</summary>
    public LogSettings? Logging { get; set; }
    /// <summary>Provisioned Store packages, as the PC last reported them.</summary>
    public List<string> WindowsPackages { get; set; } = new();
}

/// <summary>An allowed install (an installer and what it installed), as the PC reported it.</summary>
public sealed class InstallRow
{
    public string DeviceId { get; set; } = "";
    public InstallReport Report { get; set; } = new();
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset Updated { get; set; }
}

public sealed record LogRow(long Seq, DateTimeOffset Time, DateTimeOffset Received, string Level, string Source, string Message);

public sealed class ParentRow
{
    public long Id { get; set; }
    /// <summary>The parent signs in with it. Unique, case ignored.</summary>
    public string Email { get; set; } = "";
    /// <summary>Empty for an invited parent who has not chosen a password yet.</summary>
    public string PasswordHash { get; set; } = "";
    public bool IsAdmin { get; set; }
    /// <summary>Goes up with every password change, so sessions signed in with an older one are signed out.</summary>
    public long PasswordVersion { get; set; }
    public DateTimeOffset Created { get; set; }
    /// <summary>Browser notifications: on unless the parent turned them off.</summary>
    public bool NotifyBrowser { get; set; } = true;
    /// <summary><see cref="ViewModes.Simple"/> or <see cref="ViewModes.Advanced"/>.</summary>
    public string ViewMode { get; set; } = ViewModes.Advanced;
    /// <summary>Two-step sign-in: null = off. Never sent to the page after Turn on.</summary>
    public byte[]? MfaSecret { get; set; }
    public byte[]? MfaPending { get; set; }
    public long MfaLastStep { get; set; }
}

/// <summary>Simple shows the basics and the questions. Advanced shows every detail.</summary>
public static class ViewModes
{
    public const string Simple = "simple", Advanced = "advanced";
}

/// <summary>A parent's unlock during downtime, or a lock.</summary>
public sealed class DowntimeUnlock
{
    public DateTimeOffset? Until { get; set; }
    public string? Note { get; set; }
    /// <summary>The request it answered, if any.</summary>
    public string? RequestId { get; set; }
    /// <summary>A lock: unlocks given on the PC before this time end at this time.</summary>
    public DateTimeOffset? RevokedAt { get; set; }
    /// <summary>A lock: from, and until (null = until a parent ends it).</summary>
    public DateTimeOffset? LockFrom { get; set; }
    public DateTimeOffset? LockUntil { get; set; }
    /// <summary>What a lock that has not started replaced. Cancelling it puts them back.</summary>
    public DateTimeOffset? UntilBeforeLock { get; set; }
    public DateTimeOffset? RevokedBeforeLock { get; set; }

    public DowntimeUnlock WithUnlock(DateTimeOffset until, string? note, string? requestId) => new()
    {
        Until = until, Note = note, RequestId = requestId, RevokedAt = RevokedAt,
        LockFrom = LockFrom, LockUntil = LockUntil, UntilBeforeLock = UntilBeforeLock, RevokedBeforeLock = RevokedBeforeLock,
    };
}

public sealed class UserRow
{
    public string Sid { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsAdmin { get; set; }
    public bool Disabled { get; set; }
    public bool IsChild { get; set; }
    /// <summary>The parent changed IsChild, so a rescan must not reset it.</summary>
    public bool ChildByParent { get; set; }
}

public sealed class InventoryRow
{
    public InventoryItem Item { get; set; } = new();
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    /// <summary>Appeared after the first scan, and the parent has not looked at it yet.</summary>
    public bool IsNew { get; set; }
    public bool Removed { get; set; }
    /// <summary>Not filled in yet.</summary>
    public DateTimeOffset? LastRun { get; set; }
    /// <summary>For example "safe", "caution", "unsafe". Not filled in yet.</summary>
    public string? SafetyLevel { get; set; }
    /// <summary>A sentence. Not filled in yet.</summary>
    public string? About { get; set; }
}

public sealed class RequestRow
{
    public string Id { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string AgentId { get; set; } = "";
    public DateTimeOffset Created { get; set; }
    public UnblockRequest Request { get; set; } = new();
    public RequestStatus Status { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public long? PolicyRevision { get; set; }
    public string? Message { get; set; }
    /// <summary>For an approved YouTube request: video or channel.</summary>
    public string? Scope { get; set; }
    /// <summary>For a program allowed "until downtime", without a rule.</summary>
    public DateTimeOffset? Until { get; set; }

    public RequestState ToState() => new()
    {
        Id = AgentId, Status = Status, DecidedAt = DecidedAt, PolicyRevision = PolicyRevision, Message = Message, Scope = Scope, Until = Until,
    };
}

public sealed class EventRow
{
    public AgentEvent Event { get; set; } = new();
    public DateTimeOffset Received { get; set; }
}

public sealed class RevisionRow
{
    public long Revision { get; set; }
    public DateTimeOffset Created { get; set; }
    public string Reason { get; set; } = "";
    public string EnvelopeJson { get; set; } = "";
}

public sealed class PairingCodeRow
{
    public long Id { get; set; }
    public string Code { get; set; } = "";
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset Expires { get; set; }
}

/// <summary>A connection, optionally in a transaction, so that several store operations can commit together.</summary>
public sealed class Tx : IDisposable
{
    readonly SqliteConnection _c;
    readonly SqliteTransaction? _t;

    public Tx(SqliteConnection c, bool transaction)
    {
        _c = c;
        _t = transaction ? c.BeginTransaction() : null;
    }

    public SqliteCommand Cmd(string sql, params (string Name, object? Value)[] args)
    {
        var cmd = _c.CreateCommand();
        cmd.Transaction = _t;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    public int Exec(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        return cmd.ExecuteNonQuery();
    }

    public object? Scalar(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    public void Commit() => _t?.Commit();

    public void Dispose()
    {
        _t?.Dispose();
        _c.Dispose();
    }
}

/// <summary>All database access. Methods take an optional <see cref="Tx"/> to join a transaction.</summary>
public sealed partial class Store(Database db)
{
    public Tx Begin() => new(db.Open(), transaction: true);

    T With<T>(Tx? tx, Func<Tx, T> f)
    {
        if (tx != null) return f(tx);
        using var t = new Tx(db.Open(), transaction: false);
        return f(t);
    }

    void With(Tx? tx, Action<Tx> f) => With(tx, t => { f(t); return 0; });

    static string Ts(DateTimeOffset t) => Timestamps.ToText(t);
    static DateTimeOffset ParseTs(string s) => Timestamps.Parse(s);
    static DateTimeOffset? ParseTsOrNull(SqliteDataReader r, string col) => r[col] is string s ? ParseTs(s) : null;
    static string? Str(SqliteDataReader r, string col) => r[col] as string;
    static T? Json<T>(SqliteDataReader r, string col) where T : class => r[col] is string s ? KcJson.Deserialize<T>(s) : null;
    static string J<T>(T value) => KcJson.Serialize(value);

    // ------------------------------------------------------------------ settings

    public string? GetSetting(string key, Tx? tx = null) =>
        With(tx, t => t.Scalar("SELECT value FROM settings WHERE key = $k", ("$k", key)) as string);

    public void SetSetting(string key, string value, Tx? tx = null) =>
        With(tx, t => t.Exec("INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            ("$k", key), ("$v", value)));

    public bool DeleteSetting(string key, Tx? tx = null) =>
        With(tx, t => t.Exec("DELETE FROM settings WHERE key = $k", ("$k", key)) > 0);

    // ------------------------------------------------------------------ parent accounts

    static ParentRow MapParent(SqliteDataReader r) => new()
    {
        Id = (long)r["id"], Email = (string)r["email"], PasswordHash = (string)r["password_hash"],
        IsAdmin = (long)r["is_admin"] != 0, PasswordVersion = (long)r["password_version"], Created = ParseTs((string)r["created"]),
        NotifyBrowser = (long)r["notify_browser"] != 0, ViewMode = Str(r, "view_mode") ?? ViewModes.Advanced,
        MfaSecret = r["mfa_secret"] as byte[], MfaPending = r["mfa_pending"] as byte[], MfaLastStep = (long)r["mfa_last_step"],
    };

    public int CountParents(Tx? tx = null) => With(tx, t => Convert.ToInt32(t.Scalar("SELECT COUNT(*) FROM users")));

    public int CountDevices(Tx? tx = null) => With(tx, t => Convert.ToInt32(t.Scalar("SELECT COUNT(*) FROM devices")));

    public List<ParentRow> ListParents(Tx? tx = null) => With(tx, t => t.Query("SELECT * FROM users ORDER BY id", MapParent));

    public ParentRow? GetParent(long id, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM users WHERE id = $id", MapParent, ("$id", id)).FirstOrDefault());

    public ParentRow? GetParentByEmail(string email, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM users WHERE email = $e", MapParent, ("$e", email)).FirstOrDefault());

    /// <summary>
    /// Creates the first administrator in one transaction, only while there are no accounts, so that two people who open a
    /// new server's page at once cannot both become its administrator. Null if one exists.
    /// </summary>
    public ParentRow? AddFirstAdmin(string email, string passwordHash, DateTimeOffset now, string viewMode)
    {
        using var tx = Begin();
        if (CountParents(tx) > 0) return null;
        var row = AddParent(email, passwordHash, now, viewMode, tx);
        tx.Commit();
        return row;
    }

    /// <summary>Every parent is an administrator. Null if a parent already has that email.</summary>
    public ParentRow? AddParent(string email, string passwordHash, DateTimeOffset now, string viewMode, Tx? tx = null) => With(tx, t =>
        t.Scalar("""
            INSERT INTO users (email, password_hash, is_admin, password_version, created, view_mode)
            VALUES ($e, $h, 1, 1, $c, $v) ON CONFLICT (email) DO NOTHING RETURNING id
            """, ("$e", email), ("$h", passwordHash), ("$c", Ts(now)), ("$v", viewMode)) is { } id ? GetParent(Convert.ToInt64(id), t) : null);

    /// <summary>False when <paramref name="by"/> is the parent itself or is gone: in one statement, so two parents
    /// removing each other at once can't leave the server with no parent (and its first-run form open).</summary>
    public bool DeleteParent(long id, long by, Tx? tx = null) => With(tx, t => t.Exec(
        "DELETE FROM users WHERE id = $id AND id <> $by AND EXISTS (SELECT 1 FROM users WHERE id = $by)", ("$id", id), ("$by", by)) > 0);

    /// <summary>Also signs out its existing sessions, and ends its password reset links.</summary>
    public void SetParentPassword(long id, string passwordHash, Tx? tx = null) =>
        With(tx, t => t.Exec("""
            UPDATE users SET password_hash = $h, password_version = password_version + 1 WHERE id = $id;
            DELETE FROM password_resets WHERE user_id = $id;
            """, ("$id", id), ("$h", passwordHash)));

    /// <summary>Turn on… in Settings › Account: a new secret, used only once its first code is right.</summary>
    public void SetMfaPending(long id, byte[] secret, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE users SET mfa_pending = $p WHERE id = $id", ("$id", id), ("$p", secret)));

    /// <summary>The pending secret becomes the parent's, and their other sessions are signed out. False if the
    /// pending secret changed meanwhile (Turn on pressed again in another tab).</summary>
    public bool TurnOnMfa(long id, byte[] pending, long step, Tx? tx = null) => With(tx, t => t.Exec("""
        UPDATE users SET mfa_secret = mfa_pending, mfa_pending = NULL, mfa_last_step = $s, password_version = password_version + 1
        WHERE id = $id AND mfa_pending = $p
        """, ("$id", id), ("$p", pending), ("$s", step)) > 0);

    /// <summary>Also signs out the parent's other sessions. False for an unknown parent.</summary>
    public bool TurnOffMfa(long id, Tx? tx = null) => With(tx, t => t.Exec("""
        UPDATE users SET mfa_secret = NULL, mfa_pending = NULL, mfa_last_step = 0, password_version = password_version + 1 WHERE id = $id
        """, ("$id", id)) > 0);

    /// <summary>Uses up a code: false if this or a later one was used already, also by a request at the same moment.</summary>
    public bool UseMfaStep(long id, long step, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE users SET mfa_last_step = $s WHERE id = $id AND mfa_last_step < $s", ("$id", id), ("$s", step)) > 0);

    /// <summary>False if another parent has that email.</summary>
    public bool SetParentEmail(long id, string email, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE users SET email = $e WHERE id = $id AND NOT EXISTS (SELECT 1 FROM users WHERE email = $e AND id <> $id)",
            ("$id", id), ("$e", email)) > 0);

    /// <summary>A new link for the password reset or invitation email: the token goes in the link, only its hash is kept.</summary>
    public string AddPasswordReset(long userId, DateTimeOffset now, TimeSpan valid, Tx? tx = null)
    {
        var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        With(tx, t => t.Exec("""
            DELETE FROM password_resets WHERE expires < $c;
            INSERT INTO password_resets (token_hash, user_id, created, expires) VALUES ($t, $u, $c, $x);
            """, ("$t", TokenHash(token)), ("$u", userId), ("$c", Ts(now)), ("$x", Ts(now + valid))));
        return token;
    }

    /// <summary>How many reset or invitation links the parent got since then.</summary>
    public int CountPasswordResets(long userId, DateTimeOffset since, Tx? tx = null) => With(tx, t =>
        Convert.ToInt32(t.Scalar("SELECT COUNT(*) FROM password_resets WHERE user_id = $u AND created >= $s", ("$u", userId), ("$s", Ts(since)))));

    /// <summary>
    /// Uses up the link: the parent it is for, while it is valid. Null for an unknown, used or expired link. Deleted in
    /// the same statement, so that two uses at once cannot both get the parent.
    /// </summary>
    public ParentRow? UsePasswordReset(string? token, DateTimeOffset now, Tx? tx = null) => string.IsNullOrEmpty(token) ? null : With(tx, t =>
        t.Scalar("DELETE FROM password_resets WHERE token_hash = $t AND expires > $n RETURNING user_id", ("$t", TokenHash(token)), ("$n", Ts(now))) is { } id
            ? GetParent(Convert.ToInt64(id), t) : null);

    /// <summary>The parent a valid link is for, without using it up: two-step sign-in asks for the code first.</summary>
    public ParentRow? PeekPasswordReset(string? token, DateTimeOffset now, Tx? tx = null) => string.IsNullOrEmpty(token) ? null : With(tx, t =>
        t.Scalar("SELECT user_id FROM password_resets WHERE token_hash = $t AND expires > $n", ("$t", TokenHash(token)), ("$n", Ts(now))) is { } id
            ? GetParent(Convert.ToInt64(id), t) : null);

    static string TokenHash(string token) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    public void SetParentViewMode(long id, string viewMode, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE users SET view_mode = $v WHERE id = $id", ("$id", id), ("$v", viewMode)));

    public HashSet<string> GetOnboardingFlags(long userId, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT flag FROM onboarding_flags WHERE user_id = $u", r => r.GetString(0), ("$u", userId)).ToHashSet());

    public void SetOnboardingFlag(long userId, string flag, Tx? tx = null) =>
        With(tx, t => t.Exec("INSERT OR IGNORE INTO onboarding_flags (user_id, flag) VALUES ($u, $f)", ("$u", userId), ("$f", flag)));

    // ------------------------------------------------------------------ pairing codes

    public long AddPairingCode(string normalizedCode, DateTimeOffset created, DateTimeOffset expires, Tx? tx = null) =>
        With(tx, t => Convert.ToInt64(t.Scalar(
            "INSERT INTO pairing_codes (code, created, expires) VALUES ($c, $cr, $e) RETURNING id",
            ("$c", normalizedCode), ("$cr", Ts(created)), ("$e", Ts(expires)))));

    public List<PairingCodeRow> ActivePairingCodes(DateTimeOffset now, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM pairing_codes WHERE expires > $now ORDER BY id DESC",
            r => new PairingCodeRow { Id = (long)r["id"], Code = (string)r["code"], Created = ParseTs((string)r["created"]), Expires = ParseTs((string)r["expires"]) },
            ("$now", Ts(now))));

    /// <summary>True if it existed and had not expired. A code works once.</summary>
    public bool ConsumePairingCode(string normalizedCode, DateTimeOffset now, Tx? tx = null) =>
        With(tx, t => t.Exec("DELETE FROM pairing_codes WHERE code = $c AND expires > $now", ("$c", normalizedCode), ("$now", Ts(now))) > 0);

    public bool DeletePairingCode(long id, Tx? tx = null) => With(tx, t => t.Exec("DELETE FROM pairing_codes WHERE id = $id", ("$id", id)) > 0);

    public void PurgeExpiredPairingCodes(DateTimeOffset now, Tx? tx = null) =>
        With(tx, t => t.Exec("DELETE FROM pairing_codes WHERE expires <= $now", ("$now", Ts(now))));

    // ------------------------------------------------------------------ devices

    /// <summary>In synced mode its Websites and YouTube settings are the family's shared ones, not these.</summary>
    public void AddDevice(DeviceRow d, Tx? tx = null) => With(tx, t =>
    {
        bool synced = Synced(t);
        t.Exec("""
            INSERT INTO devices (id, name, token_hash, created, agent_version, os_json, mode, default_action, web_json, youtube_json, utilities_json, limits_json)
            VALUES ($id, $name, $th, $created, $av, $os, $mode, $da, $web, $yt, $ut, $li)
            """, ("$id", d.Id), ("$name", d.Name), ("$th", d.TokenHash), ("$created", Ts(d.Created)), ("$av", d.AgentVersion),
            ("$os", d.Os is null ? null : J(d.Os)), ("$mode", KcJson.EnumName(d.Mode)), ("$da", KcJson.EnumName(d.DefaultAction)),
            ("$web", J(synced ? InitialPolicyBuilder.DefaultWeb() : d.Web)), ("$yt", J(synced ? OwnYouTube(d.YouTube) : d.YouTube)), ("$ut", J(d.Utilities)),
            // A new server's starting time limits (ProgramCategories.SeedDefaultLimits), for a PC with its own settings.
            ("$li", synced ? null : GetSetting(ProgramCategories.DefaultLimitsSetting, t)));
    });

    static DeviceRow MapDevice(SqliteDataReader r) => new()
    {
        Id = (string)r["id"],
        Name = (string)r["name"],
        TokenHash = (string)r["token_hash"],
        Created = ParseTs((string)r["created"]),
        LastSeen = ParseTsOrNull(r, "last_seen"),
        AgentVersion = Str(r, "agent_version"),
        Os = Json<OsInfo>(r, "os_json"),
        Status = Json<AgentStatus>(r, "status_json"),
        Browsers = Json<List<BrowserInfo>>(r, "browsers_json"),
        AppliedRevision = (long)r["applied_revision"],
        LastScan = ParseTsOrNull(r, "last_scan"),
        AlertsSeen = ParseTsOrNull(r, "alerts_seen"),
        Mode = LenientEnumConverter<PolicyMode>.Parse(Str(r, "mode"), PolicyDefaults.Mode),
        DefaultAction = LenientEnumConverter<RuleAction>.Parse(Str(r, "default_action"), PolicyDefaults.DefaultAction),
        Web = Json<WebSettings>(r, "web_json") ?? InitialPolicyBuilder.DefaultWeb(),
        YouTube = Json<YouTubeSettings>(r, "youtube_json") ?? new(),
        Utilities = Json<Dictionary<string, bool>>(r, "utilities_json") ?? new(),
        InitialPolicy = (long)r["initial_policy"] != 0,
        Downtime = Json<DowntimeSettings>(r, "downtime_json"),
        Unlock = Json<DowntimeUnlock>(r, "unlock_json"),
        Limits = Json<LimitSettings>(r, "limits_json"),
        LimitExtra = Json<List<ExtraTime>>(r, "limit_extra_json") ?? new(),
        Off = Json<TurnedOff>(r, "off_json"),
        Update = Json<ClientUpdate>(r, "update_json"),
        TimeZoneFix = ParseTsOrNull(r, "time_zone_fix"),
        InstallFirefoxAt = ParseTsOrNull(r, "install_firefox_at"),
        SafetyDefaults = (int)(long)r["safety_defaults"],
        Logging = Json<LogSettings>(r, "logging_json"),
        WindowsPackages = Json<List<string>>(r, "windows_packages_json") ?? new(),
    };

    // In synced mode, the row's Websites, YouTube and Downtime settings and safety defaults' version are the family's
    // shared ones (WithShared).

    public DeviceRow? GetDevice(string id, Tx? tx = null) =>
        With(tx, t => WithShared(t.Query("SELECT * FROM devices WHERE id = $id", MapDevice, ("$id", id)), t).FirstOrDefault());

    public DeviceRow? GetDeviceByTokenHash(string tokenHash, Tx? tx = null) =>
        With(tx, t => WithShared(t.Query("SELECT * FROM devices WHERE token_hash = $h", MapDevice, ("$h", tokenHash)), t).FirstOrDefault());

    public List<DeviceRow> ListDevices(Tx? tx = null) =>
        With(tx, t => WithShared(t.Query("SELECT * FROM devices ORDER BY name COLLATE NOCASE", MapDevice), t));

    public void TouchDevice(string id, DateTimeOffset now, string? agentVersion, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE devices SET last_seen = $now, agent_version = COALESCE($av, agent_version) WHERE id = $id",
            ("$id", id), ("$now", Ts(now)), ("$av", agentVersion)));

    /// <summary>True only for the one request that changed it.</summary>
    public bool SetAgentVersion(string id, string agentVersion) =>
        With(null, t => t.Exec("UPDATE devices SET agent_version = $av WHERE id = $id AND agent_version IS NOT $av", ("$id", id), ("$av", agentVersion))) == 1;

    public void SetDeviceStatus(string id, AgentStatus status, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE devices SET status_json = $s, applied_revision = $rev WHERE id = $id",
            ("$id", id), ("$s", J(status)), ("$rev", status.AppliedRevision)));

    public void SetDeviceInventoryInfo(string id, OsInfo? os, List<BrowserInfo>? browsers, DateTimeOffset? lastScan, Tx? tx = null) =>
        With(tx, t => t.Exec("""
            UPDATE devices SET os_json = COALESCE($os, os_json), browsers_json = COALESCE($b, browsers_json),
                               last_scan = COALESCE($ls, last_scan) WHERE id = $id
            """, ("$id", id), ("$os", os is null ? null : J(os)), ("$b", browsers is null ? null : J(browsers)),
            ("$ls", lastScan is null ? null : Ts(lastScan.Value))));

    /// <summary>Returns whether the list changed.</summary>
    public bool SetWindowsPackages(string id, IEnumerable<string> packages, Tx? tx = null) => With(tx, t =>
    {
        var json = J(packages.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList());
        return t.Exec("UPDATE devices SET windows_packages_json = $j WHERE id = $id AND COALESCE(windows_packages_json, '') <> $j", ("$id", id), ("$j", json)) > 0;
    });

    /// <summary>
    /// In synced mode, the Websites, YouTube and Downtime settings are saved as the family's shared ones, so they change
    /// for every PC.
    /// </summary>
    public void SaveDeviceSettings(DeviceRow d, Tx? tx = null) => With(tx, t =>
    {
        if (Synced(t))
        {
            t.Exec("""
                UPDATE devices SET name = $name, mode = $mode, default_action = $da, youtube_json = $yt,
                                   utilities_json = $ut, initial_policy = $ip, logging_json = $lg WHERE id = $id
                """, ("$id", d.Id), ("$name", d.Name), ("$mode", KcJson.EnumName(d.Mode)), ("$da", KcJson.EnumName(d.DefaultAction)),
                ("$yt", J(OwnYouTube(d.YouTube))), ("$ut", J(d.Utilities)), ("$ip", d.InitialPolicy ? 1 : 0),
                ("$lg", d.Logging is null ? null : J(d.Logging)));
            SaveShared(new SharedSettings { Web = d.Web, YouTube = d.YouTube, Downtime = d.Downtime, Limits = d.Limits }, t);
            return;
        }
        t.Exec("""
            UPDATE devices SET name = $name, mode = $mode, default_action = $da, web_json = $web, youtube_json = $yt,
                               utilities_json = $ut, initial_policy = $ip, downtime_json = $dt, logging_json = $lg, limits_json = $li WHERE id = $id
            """, ("$id", d.Id), ("$name", d.Name), ("$mode", KcJson.EnumName(d.Mode)), ("$da", KcJson.EnumName(d.DefaultAction)),
            ("$web", J(d.Web)), ("$yt", J(d.YouTube)), ("$ut", J(d.Utilities)), ("$ip", d.InitialPolicy ? 1 : 0),
            ("$dt", d.Downtime is null ? null : J(d.Downtime)), ("$lg", d.Logging is null ? null : J(d.Logging)),
            ("$li", d.Limits is null ? null : J(d.Limits.CategoriesOnly())));
    });

    // ------------------------------------------------------------------ debugging logs

    /// <summary>
    /// A line sent before is kept once, by its ID. Keeps only the newest <see cref="LogLimits.Kept"/> of the PC. Returns
    /// how many were new.
    /// </summary>
    public int AddLogs(string deviceId, IEnumerable<LogEntry> entries, DateTimeOffset now, Tx? tx = null) => With(tx, t =>
    {
        int added = 0;
        foreach (var e in entries)
            added += t.Exec("""
                INSERT INTO device_logs (device_id, id, time, received, level, source, message) VALUES ($d, $id, $t, $now, $l, $s, $m)
                ON CONFLICT(device_id, id) DO NOTHING
                """, ("$d", deviceId), ("$id", e.Id), ("$t", Ts(e.Time)), ("$now", Ts(now)), ("$l", e.Level), ("$s", e.Source), ("$m", e.Message));
        if (added > 0)
            t.Exec("""
                DELETE FROM device_logs WHERE device_id = $d AND seq NOT IN
                    (SELECT seq FROM device_logs WHERE device_id = $d ORDER BY time DESC, seq DESC LIMIT $n)
                """, ("$d", deviceId), ("$n", LogLimits.Kept));
        return added;
    });

    /// <summary>Newest first, from <paramref name="minLevel"/> up.</summary>
    public List<LogRow> ListLogs(string deviceId, string? minLevel, int limit, Tx? tx = null) => With(tx, t => t.Query("""
        SELECT seq, time, received, level, source, message FROM device_logs
        WHERE device_id = $d AND (CASE level WHEN 'error' THEN 2 WHEN 'warn' THEN 1 ELSE 0 END) >= $r
        ORDER BY time DESC, seq DESC LIMIT $n
        """, r => new LogRow((long)r["seq"], ParseTs((string)r["time"]), ParseTs((string)r["received"]), (string)r["level"], (string)r["source"], (string)r["message"]),
        ("$d", deviceId), ("$r", LogLevels.Rank(minLevel)), ("$n", limit)));

    public int ClearLogs(string deviceId, Tx? tx = null) => With(tx, t => t.Exec("DELETE FROM device_logs WHERE device_id = $d", ("$d", deviceId)));

    public void SetOff(string id, TurnedOff? off, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE devices SET off_json = $o WHERE id = $id", ("$id", id), ("$o", off is null ? null : J(off))));

    public void SetUpdate(string id, ClientUpdate? update, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE devices SET update_json = $u WHERE id = $id", ("$id", id), ("$u", update is null ? null : J(update))));

    /// <summary>The caller drops older days.</summary>
    public void SetLimitExtra(string id, List<ExtraTime> extra, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE devices SET limit_extra_json = $e WHERE id = $id", ("$id", id), ("$e", J(extra))));

    public void SetUnlock(string id, DowntimeUnlock unlock, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE devices SET unlock_json = $u WHERE id = $id", ("$id", id), ("$u", J(unlock))));

    /// <summary>In synced mode, the version that the shared rules have.</summary>
    public void SetSafetyDefaults(string id, int version, Tx? tx = null) => With(tx, t =>
    {
        if (Synced(t)) SetSetting(SharedSafetySetting, version.ToString(System.Globalization.CultureInfo.InvariantCulture), t);
        else t.Exec("UPDATE devices SET safety_defaults = $v WHERE id = $id", ("$id", id), ("$v", version));
    });

    public void SetTimeZoneFix(string id, DateTimeOffset when, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE devices SET time_zone_fix = $w WHERE id = $id", ("$id", id), ("$w", Ts(when))));

    public void SetInstallFirefox(string id, DateTimeOffset when, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE devices SET install_firefox_at = $w WHERE id = $id", ("$id", id), ("$w", Ts(when))));

    public void SetAlertsSeen(string id, DateTimeOffset now, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE devices SET alerts_seen = $now WHERE id = $id", ("$id", id), ("$now", Ts(now))));

    public bool DeleteDevice(string id, Tx? tx = null) => With(tx, t => t.Exec("DELETE FROM devices WHERE id = $id", ("$id", id)) > 0);

    // ------------------------------------------------------------------ accounts on a PC

    static UserRow MapUser(SqliteDataReader r) => new()
    {
        Sid = (string)r["sid"], Name = (string)r["name"], IsAdmin = (long)r["is_admin"] != 0, Disabled = (long)r["disabled"] != 0,
        IsChild = (long)r["is_child"] != 0, ChildByParent = (long)r["child_by_parent"] != 0,
    };

    public List<UserRow> GetUsers(string deviceId, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM device_users WHERE device_id = $d ORDER BY name COLLATE NOCASE", MapUser, ("$d", deviceId)));

    /// <summary>
    /// New standard accounts count as children unless the parent decided otherwise. Returns true if the set of children
    /// changed. An empty list means the PC could not read its accounts, so the stored ones are kept.
    /// </summary>
    public bool SyncUsers(string deviceId, List<DeviceUser> users, Tx? tx = null) => With(tx, t =>
    {
        if (!users.Any(u => !string.IsNullOrWhiteSpace(u.Sid))) return false;
        var before = GetUsers(deviceId, t).ToDictionary(u => u.Sid, StringComparer.OrdinalIgnoreCase);
        var childrenBefore = before.Values.Where(u => u.IsChild).Select(u => u.Sid).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in users.Where(u => !string.IsNullOrWhiteSpace(u.Sid)))
        {
            seen.Add(u.Sid);
            bool isChild = before.TryGetValue(u.Sid, out var old) && old.ChildByParent ? old.IsChild : u.IsChildByDefault;
            t.Exec("""
                INSERT INTO device_users (device_id, sid, name, is_admin, disabled, is_child) VALUES ($d, $sid, $name, $admin, $dis, $child)
                ON CONFLICT(device_id, sid) DO UPDATE SET name = excluded.name, is_admin = excluded.is_admin,
                    disabled = excluded.disabled, is_child = excluded.is_child
                """, ("$d", deviceId), ("$sid", u.Sid), ("$name", u.Name), ("$admin", u.IsAdmin ? 1 : 0), ("$dis", u.Disabled ? 1 : 0), ("$child", isChild ? 1 : 0));
        }
        foreach (var gone in before.Keys.Where(s => !seen.Contains(s)))
            t.Exec("DELETE FROM device_users WHERE device_id = $d AND sid = $sid", ("$d", deviceId), ("$sid", gone));
        var childrenAfter = GetUsers(deviceId, t).Where(u => u.IsChild).Select(u => u.Sid).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return !childrenBefore.SetEquals(childrenAfter);
    });

    public bool SetChild(string deviceId, string sid, bool isChild, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE device_users SET is_child = $c, child_by_parent = 1 WHERE device_id = $d AND sid = $sid",
            ("$d", deviceId), ("$sid", sid), ("$c", isChild ? 1 : 0)) > 0);

    // ------------------------------------------------------------------ inventory

    static InventoryRow MapInventory(SqliteDataReader r) => new()
    {
        Item = KcJson.Deserialize<InventoryItem>((string)r["item_json"]) ?? new(),
        FirstSeen = ParseTs((string)r["first_seen"]),
        LastSeen = ParseTs((string)r["last_seen"]),
        IsNew = (long)r["is_new"] != 0,
        Removed = (long)r["removed"] != 0,
        LastRun = ParseTsOrNull(r, "last_run"),
        SafetyLevel = Str(r, "safety_level"),
        About = Str(r, "about"),
    };

    /// <summary>
    /// Returns how many programs are new. <paramref name="showAsNew"/> decides which of those the parent sees as new.
    /// Null means none (the first scan).
    /// </summary>
    public int ApplyInventory(string deviceId, InventoryReport report, DateTimeOffset now, Func<InventoryItem, bool>? showAsNew, Tx? tx = null) => With(tx, t =>
    {
        var known = t.Query("SELECT path, removed FROM inventory WHERE device_id = $d", r => ((string)r["path"], (long)r["removed"] != 0), ("$d", deviceId))
            .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase);
        int added = 0;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in report.Programs.Where(p => !string.IsNullOrWhiteSpace(p.Path)))
        {
            if (!present.Add(item.Path)) continue;
            bool isNewPath = !known.ContainsKey(item.Path);
            if (isNewPath) added++;
            t.Exec("""
                INSERT INTO inventory (device_id, path, item_json, first_seen, last_seen, is_new, removed)
                VALUES ($d, $p, $j, $now, $now, $new, 0)
                ON CONFLICT(device_id, path) DO UPDATE SET item_json = excluded.item_json, last_seen = excluded.last_seen, removed = 0
                """, ("$d", deviceId), ("$p", item.Path), ("$j", J(item)), ("$now", Ts(now)), ("$new", isNewPath && showAsNew != null && showAsNew(item) ? 1 : 0));
        }
        var removed = report.Full
            ? known.Where(k => !k.Value && !present.Contains(k.Key)).Select(k => k.Key).ToList()
            : report.Removed;
        foreach (var path in removed)
            t.Exec("UPDATE inventory SET removed = 1, is_new = 0, last_seen = $now WHERE device_id = $d AND path = $p",
                ("$d", deviceId), ("$p", path), ("$now", Ts(now)));
        return added;
    });

    public List<InventoryRow> GetInventory(string deviceId, bool includeRemoved = false, Tx? tx = null) =>
        With(tx, t => t.Query($"SELECT * FROM inventory WHERE device_id = $d{(includeRemoved ? "" : " AND removed = 0")} ORDER BY is_new DESC, path",
            MapInventory, ("$d", deviceId)));

    /// <summary>The programs a rescan found that are not on the PC's list. Replaces the previous results.</summary>
    public void SetScanResults(string deviceId, DateTimeOffset scannedAt, List<InventoryItem> programs, Tx? tx = null) => With(tx, t => t.Exec("""
        INSERT INTO scan_results (device_id, scanned_at, programs_json) VALUES ($d, $at, $j)
        ON CONFLICT(device_id) DO UPDATE SET scanned_at = excluded.scanned_at, programs_json = excluded.programs_json
        """, ("$d", deviceId), ("$at", Ts(scannedAt)), ("$j", J(programs))));

    public (DateTimeOffset ScannedAt, List<InventoryItem> Programs)? GetScanResults(string deviceId, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT scanned_at, programs_json FROM scan_results WHERE device_id = $d",
            r => ((DateTimeOffset, List<InventoryItem>)?)(ParseTs((string)r["scanned_at"]), Json<List<InventoryItem>>(r, "programs_json") ?? new()), ("$d", deviceId)).FirstOrDefault());

    public bool ClearScanResults(string deviceId, Tx? tx = null) => With(tx, t => t.Exec("DELETE FROM scan_results WHERE device_id = $d", ("$d", deviceId)) > 0);

    public List<InventoryRow> GetNewInventory(string deviceId, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM inventory WHERE device_id = $d AND is_new = 1 AND removed = 0 ORDER BY path", MapInventory, ("$d", deviceId)));

    public InventoryRow? GetInventoryItem(string deviceId, string path, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM inventory WHERE device_id = $d AND path = $p", MapInventory, ("$d", deviceId), ("$p", path)).FirstOrDefault());

    /// <summary>When none is new any more, the "new programs" notification is resolved.</summary>
    public int MarkProgramsSeen(string deviceId, IEnumerable<string> paths, Tx? tx = null) => With(tx, t =>
    {
        var n = paths.Sum(p => t.Exec("UPDATE inventory SET is_new = 0 WHERE device_id = $d AND path = $p", ("$d", deviceId), ("$p", p)));
        if (CountNewPrograms(deviceId, t) == 0) ResolveNotifications(null, "newPrograms:" + deviceId, "reviewed", DateTimeOffset.UtcNow, t);
        return n;
    });

    /// <summary>The page redraws when this changes.</summary>
    public DateTimeOffset? InventoryChanged(string deviceId, Tx? tx = null) =>
        With(tx, t => t.Scalar("SELECT MAX(last_seen) FROM inventory WHERE device_id = $d", ("$d", deviceId)) is string s ? ParseTs(s) : (DateTimeOffset?)null);

    public int CountNewPrograms(string deviceId, Tx? tx = null) =>
        With(tx, t => Convert.ToInt32(t.Scalar("SELECT COUNT(*) FROM inventory WHERE device_id = $d AND is_new = 1 AND removed = 0", ("$d", deviceId))));

    // ------------------------------------------------------------------ rules

    static ProgramRule MapRule(SqliteDataReader r) => new()
    {
        Id = (string)r["id"],
        Action = LenientEnumConverter<RuleAction>.Parse((string)r["action"], RuleAction.Unknown),
        Type = LenientEnumConverter<RuleType>.Parse((string)r["type"], RuleType.Unknown),
        Value = (string)r["value"],
        Conditions = Json<RuleConditions>(r, "conditions_json"),
        Description = Str(r, "description"),
        Source = LenientEnumConverter<RuleSource>.Parse((string)r["source"], RuleSource.Parent),
        InstallId = Str(r, "install_id"),
        AllowChildren = r["allow_children"] is long c && c != 0 ? true : null,
        Muted = r["muted"] is long m ? m != 0 : null,
    };

    static long? ChildrenFlag(ProgramRule r) => r.AllowsChildren ? 1 : null;
    static long? MutedFlag(ProgramRule r) => r.Muted is bool m ? (m ? 1 : 0) : null;

    static string? ConditionsJson(ProgramRule r) => r.Type == RuleType.Conditions && r.Conditions != null ? J(r.Conditions.Clean()) : null;

    // In synced mode every PC has the same rules, kept once (shared_rules). deviceId then only says which PC a new rule
    // came from (null: the parent made it under House rules).

    (string Table, string Where, (string, object?)[] Args) RulesOf(string? deviceId, Tx t) => Synced(t)
        ? ("shared_rules", "1 = 1", [])
        : ("rules", "device_id = $d", [("$d", deviceId ?? throw new InvalidOperationException("Rules belong to a PC unless the settings are synced."))]);

    public List<ProgramRule> GetRules(string? deviceId, Tx? tx = null) => With(tx, t =>
    {
        var x = RulesOf(deviceId, t);
        return t.Query($"SELECT * FROM {x.Table} WHERE {x.Where} ORDER BY position, created", MapRule, x.Args);
    });

    public ProgramRule? GetRule(string? deviceId, string ruleId, Tx? tx = null) => With(tx, t =>
    {
        var x = RulesOf(deviceId, t);
        return t.Query($"SELECT * FROM {x.Table} WHERE {x.Where} AND id = $id", MapRule, [.. x.Args, ("$id", ruleId)]).FirstOrDefault();
    });

    /// <summary>At the end of the list, each with a new ID.</summary>
    public void AddRules(string? deviceId, IEnumerable<ProgramRule> rules, DateTimeOffset now, Tx? tx = null) => With(tx, t =>
    {
        var x = RulesOf(deviceId, t);
        bool shared = x.Table == "shared_rules";
        var originName = shared && deviceId != null ? t.Scalar("SELECT name FROM devices WHERE id = $d", ("$d", deviceId)) as string : null;
        var pos = Convert.ToInt64(t.Scalar($"SELECT COALESCE(MAX(position), 0) FROM {x.Table} WHERE {x.Where}", x.Args));
        foreach (var r in rules)
        {
            r.Id ??= NewId("r");
            (string, object?)[] values =
            [
                ("$id", r.Id), ("$pos", ++pos), ("$a", KcJson.EnumName(r.Action)), ("$t", KcJson.EnumName(r.Type)),
                ("$v", r.Value), ("$c", ConditionsJson(r)), ("$desc", r.Description), ("$src", KcJson.EnumName(r.Source)),
                ("$inst", r.Source == RuleSource.Installer ? r.InstallId : null), ("$now", Ts(now)), ("$ch", ChildrenFlag(r)),
                ("$mu", MutedFlag(r)),
            ];
            if (shared)
                t.Exec("""
                    INSERT INTO shared_rules (id, position, action, type, value, conditions_json, description, source, install_id, created, updated, origin_device, origin_name, allow_children, muted)
                    VALUES ($id, $pos, $a, $t, $v, $c, $desc, $src, $inst, $now, $now, $od, $on, $ch, $mu)
                    """, [.. values, ("$od", deviceId), ("$on", originName)]);
            else
                t.Exec("""
                    INSERT INTO rules (id, device_id, position, action, type, value, conditions_json, description, source, install_id, created, updated, allow_children, muted)
                    VALUES ($id, $d, $pos, $a, $t, $v, $c, $desc, $src, $inst, $now, $now, $ch, $mu)
                    """, [.. values, ("$d", deviceId)]);
        }
    });

    public bool UpdateRule(string? deviceId, ProgramRule r, DateTimeOffset now, Tx? tx = null) => With(tx, t =>
    {
        var x = RulesOf(deviceId, t);
        return t.Exec($"""
            UPDATE {x.Table} SET action = $a, type = $t, value = $v, conditions_json = $c, description = $desc, allow_children = $ch, muted = $mu, updated = $now WHERE {x.Where} AND id = $id
            """, [.. x.Args, ("$id", r.Id), ("$a", KcJson.EnumName(r.Action)), ("$t", KcJson.EnumName(r.Type)), ("$v", r.Value),
            ("$c", ConditionsJson(r)), ("$desc", r.Description), ("$ch", ChildrenFlag(r)), ("$mu", MutedFlag(r)), ("$now", Ts(now))]) > 0;
    });

    public bool DeleteRule(string? deviceId, string ruleId, Tx? tx = null) => With(tx, t =>
    {
        var x = RulesOf(deviceId, t);
        return t.Exec($"DELETE FROM {x.Table} WHERE {x.Where} AND id = $id", [.. x.Args, ("$id", ruleId)]) > 0;
    });

    /// <summary>They are replaced as a whole when the PC reports the install again.</summary>
    public int DeleteInstallRules(string? deviceId, string installId, Tx? tx = null) => With(tx, t =>
    {
        var x = RulesOf(deviceId, t);
        return t.Exec($"DELETE FROM {x.Table} WHERE {x.Where} AND install_id = $i", [.. x.Args, ("$i", installId)]);
    });

    // ------------------------------------------------------------------ installs

    static InstallRow MapInstall(SqliteDataReader r) => new()
    {
        DeviceId = (string)r["device_id"],
        Report = KcJson.Deserialize<InstallReport>((string)r["json"]) ?? new(),
        Created = ParseTs((string)r["created"]),
        Updated = ParseTs((string)r["updated"]),
    };

    public InstallRow? GetInstall(string deviceId, string id, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM installs WHERE device_id = $d AND id = $id", MapInstall, ("$d", deviceId), ("$id", id)).FirstOrDefault());

    public List<InstallRow> GetInstalls(string deviceId, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM installs WHERE device_id = $d ORDER BY created", MapInstall, ("$d", deviceId)));

    public void SaveInstall(string deviceId, InstallReport report, DateTimeOffset now, Tx? tx = null) => With(tx, t => t.Exec("""
        INSERT INTO installs (device_id, id, json, created, updated) VALUES ($d, $id, $j, $now, $now)
        ON CONFLICT(device_id, id) DO UPDATE SET json = excluded.json, updated = excluded.updated
        """, ("$d", deviceId), ("$id", report.Id), ("$j", J(report)), ("$now", Ts(now))));

    // ------------------------------------------------------------------ policy revisions

    public long LatestRevision(string deviceId, Tx? tx = null) =>
        With(tx, t => Convert.ToInt64(t.Scalar("SELECT COALESCE(MAX(revision), 0) FROM policy_revisions WHERE device_id = $d", ("$d", deviceId))));

    public void AddRevision(string deviceId, long revision, string reason, string envelopeJson, DateTimeOffset now, Tx? tx = null) =>
        With(tx, t => t.Exec("INSERT INTO policy_revisions (device_id, revision, created, reason, envelope_json) VALUES ($d, $r, $now, $why, $env)",
            ("$d", deviceId), ("$r", revision), ("$now", Ts(now)), ("$why", reason), ("$env", envelopeJson)));

    static RevisionRow MapRevision(SqliteDataReader r) => new()
    {
        Revision = (long)r["revision"], Created = ParseTs((string)r["created"]), Reason = (string)r["reason"], EnvelopeJson = (string)r["envelope_json"],
    };

    public RevisionRow? GetRevision(string deviceId, long? revision = null, Tx? tx = null) => With(tx, t => revision is null
        ? t.Query("SELECT * FROM policy_revisions WHERE device_id = $d ORDER BY revision DESC LIMIT 1", MapRevision, ("$d", deviceId)).FirstOrDefault()
        : t.Query("SELECT * FROM policy_revisions WHERE device_id = $d AND revision = $r", MapRevision, ("$d", deviceId), ("$r", revision)).FirstOrDefault());

    public List<RevisionRow> ListRevisions(string deviceId, int limit, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT device_id, revision, created, reason, '' AS envelope_json FROM policy_revisions WHERE device_id = $d ORDER BY revision DESC LIMIT $n",
            MapRevision, ("$d", deviceId), ("$n", limit)));

    // ------------------------------------------------------------------ unblock requests

    static RequestRow MapRequest(SqliteDataReader r) => new()
    {
        Id = (string)r["id"],
        DeviceId = (string)r["device_id"],
        AgentId = (string)r["agent_id"],
        Created = ParseTs((string)r["created"]),
        Request = KcJson.Deserialize<UnblockRequest>((string)r["request_json"]) ?? new(),
        Status = Enum.Parse<RequestStatus>((string)r["status"], ignoreCase: true),
        DecidedAt = ParseTsOrNull(r, "decided_at"),
        PolicyRevision = r["policy_revision"] is long rev ? rev : null,
        Message = Str(r, "message"),
        Scope = DecisionScope(Str(r, "decision_json")),
        Until = DecisionUntil(Str(r, "decision_json")),
    };

    /// <summary>The decision's "until", for a temporary approval.</summary>
    static DateTimeOffset? DecisionUntil(string? decisionJson)
    {
        if (decisionJson is null || !decisionJson.Contains("\"temporary\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(decisionJson);
            var root = doc.RootElement;
            return root.TryGetProperty("temporary", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.True
                   && root.TryGetProperty("until", out var u) && u.TryGetDateTimeOffset(out var until) ? until : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>The decision's "scope".</summary>
    static string? DecisionScope(string? decisionJson)
    {
        if (decisionJson is null) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(decisionJson);
            return doc.RootElement.TryGetProperty("scope", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Skipped if the agent already sent it (same ID). Returns the stored row.</summary>
    public RequestRow AddRequest(string deviceId, UnblockRequest req, DateTimeOffset now, Tx? tx = null) => With(tx, t =>
    {
        t.Exec("""
            INSERT INTO requests (id, device_id, agent_id, created, request_json) VALUES ($id, $d, $aid, $now, $j)
            ON CONFLICT(device_id, agent_id) DO NOTHING
            """, ("$id", NewId("q")), ("$d", deviceId), ("$aid", req.Id), ("$now", Ts(now)), ("$j", J(req)));
        return GetRequestByAgentId(deviceId, req.Id, t)!;
    });

    public RequestRow? GetRequest(string id, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM requests WHERE id = $id", MapRequest, ("$id", id)).FirstOrDefault());

    public RequestRow? GetRequestByAgentId(string deviceId, string agentId, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM requests WHERE device_id = $d AND agent_id = $a", MapRequest, ("$d", deviceId), ("$a", agentId)).FirstOrDefault());

    public List<RequestRow> ListRequests(RequestStatus? status, string? deviceId, int limit, Tx? tx = null) => With(tx, t => t.Query(
        "SELECT * FROM requests WHERE ($s IS NULL OR status = $s) AND ($d IS NULL OR device_id = $d) ORDER BY created DESC LIMIT $n",
        MapRequest, ("$s", status is null ? null : KcJson.EnumName(status.Value)), ("$d", deviceId), ("$n", limit)));

    /// <summary>False when it was answered already. Its notification is resolved with it.</summary>
    public bool DecideRequest(string id, RequestStatus status, string decisionJson, long? revision, string? message, DateTimeOffset now, Tx? tx = null) =>
        With(tx, t =>
        {
            if (t.Exec("""
                UPDATE requests SET status = $s, decided_at = $now, decision_json = $dj, policy_revision = $rev, message = $m
                WHERE id = $id AND status = 'pending'
                """, ("$id", id), ("$s", KcJson.EnumName(status)), ("$now", Ts(now)), ("$dj", decisionJson), ("$rev", revision), ("$m", message)) == 0) return false;
            ResolveNotifications(id, null, KcJson.EnumName(status), now, t);
            return true;
        });

    /// <summary>For a YouTube ask that a parent then allowed on the PC.</summary>
    public void UpdateRequest(string id, UnblockRequest req, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE requests SET request_json = $j WHERE id = $id", ("$id", id), ("$j", J(req))));

    /// <summary>On every PC, with this status ("pending", "approved", "denied").</summary>
    public int CountRequests(string status, Tx? tx = null) =>
        With(tx, t => Convert.ToInt32(t.Scalar("SELECT COUNT(*) FROM requests WHERE status = $s", ("$s", status))));

    public int CountPendingRequests(string deviceId, Tx? tx = null) =>
        With(tx, t => Convert.ToInt32(t.Scalar("SELECT COUNT(*) FROM requests WHERE device_id = $d AND status = 'pending'", ("$d", deviceId))));

    // ------------------------------------------------------------------ events

    /// <summary>Events already stored (same ID) are skipped.</summary>
    /// <param name="inserted">Collects the new events.</param>
    public (int Accepted, int Duplicates) AddEvents(string deviceId, IEnumerable<AgentEvent> events, DateTimeOffset now, Tx? tx = null, List<AgentEvent>? inserted = null) => With(tx, t =>
    {
        int ok = 0, dup = 0;
        foreach (var e in events)
        {
            int n = t.Exec("""
                INSERT INTO events (device_id, id, time, received, type, event_json) VALUES ($d, $id, $time, $now, $type, $j)
                ON CONFLICT(device_id, id) DO NOTHING
                """, ("$d", deviceId), ("$id", e.Id), ("$time", Ts(e.Time)), ("$now", Ts(now)), ("$type", e.Type), ("$j", J(e)));
            if (n > 0) { ok++; inserted?.Add(e); } else dup++;
        }
        return (ok, dup);
    });

    public List<EventRow> ListEvents(string deviceId, string? type, DateTimeOffset? before, int limit, Tx? tx = null) => With(tx, t => t.Query("""
        SELECT event_json, received FROM events WHERE device_id = $d AND ($type IS NULL OR type = $type) AND ($before IS NULL OR time < $before)
        ORDER BY time DESC LIMIT $n
        """, r => new EventRow { Event = KcJson.Deserialize<AgentEvent>((string)r["event_json"]) ?? new(), Received = ParseTs((string)r["received"]) },
        ("$d", deviceId), ("$type", type), ("$before", before is null ? null : Ts(before.Value)), ("$n", limit)));

    public int CountAlerts(string deviceId, DateTimeOffset? since, Tx? tx = null) => With(tx, t => Convert.ToInt32(t.Scalar(
        // A downtime screen that keeps failing is an alert too: the PC fell back to Windows' sign-in screen, maybe because
        // a child keeps ending it.
        """
        SELECT COUNT(*) FROM events WHERE device_id = $d AND ($since IS NULL OR received > $since)
        AND (type IN ('tamper', 'killFailed', 'uninstalled') OR type = 'downtime' AND json_extract(event_json, '$.reason') = 'screenFailed')
        """,
        ("$d", deviceId), ("$since", since is null ? null : Ts(since.Value)))));

    /// <summary>By when the server received them, because a PC's clock can be wrong.</summary>
    public int PruneEvents(DateTimeOffset olderThan, Tx? tx = null) =>
        With(tx, t => t.Exec("DELETE FROM events WHERE received < $t", ("$t", Ts(olderThan))));

    // ------------------------------------------------------------------ screen time and program time

    /// <summary>Each row replaces the stored total for its hour.</summary>
    public void ApplyUsage(string deviceId, UsageReport report, DateTimeOffset now, Tx? tx = null) => With(tx, t =>
    {
        foreach (var s in report.Screen)
            t.Exec("""
                INSERT INTO usage_screen (device_id, user_sid, day, hour, user_name, active_s, untracked_s, updated)
                VALUES ($d, $u, $day, $h, $n, $a, $x, $now)
                ON CONFLICT(device_id, user_sid, day, hour) DO UPDATE SET active_s = excluded.active_s, untracked_s = excluded.untracked_s,
                    user_name = COALESCE(excluded.user_name, user_name), updated = excluded.updated
                """, ("$d", deviceId), ("$u", s.UserSid), ("$day", s.Day), ("$h", s.Hour), ("$n", s.UserName), ("$a", s.Active),
                ("$x", s.Untracked), ("$now", Ts(now)));
        foreach (var p in report.Programs)
            t.Exec("""
                INSERT INTO usage_programs (device_id, user_sid, day, hour, path, title, used_s, open_s, updated)
                VALUES ($d, $u, $day, $h, $p, $t, $used, $open, $now)
                ON CONFLICT(device_id, user_sid, day, hour, path) DO UPDATE SET used_s = excluded.used_s, open_s = excluded.open_s,
                    title = COALESCE(excluded.title, title), updated = excluded.updated
                """, ("$d", deviceId), ("$u", p.UserSid), ("$day", p.Day), ("$h", p.Hour), ("$p", p.Path), ("$t", p.Title),
                ("$used", p.Used), ("$open", p.Open), ("$now", Ts(now)));
        foreach (var w in report.Sites)
            t.Exec("""
                INSERT INTO web_sites (device_id, user_sid, day, hour, host, user_name, pages, seconds, blocked, last, updated)
                VALUES ($d, $u, $day, $h, $host, $n, $p, $s, $b, $l, $now)
                ON CONFLICT(device_id, user_sid, day, hour, host) DO UPDATE SET pages = excluded.pages, seconds = excluded.seconds,
                    blocked = excluded.blocked, user_name = COALESCE(excluded.user_name, user_name),
                    last = COALESCE(MAX(last, excluded.last), last, excluded.last), updated = excluded.updated
                """, ("$d", deviceId), ("$u", w.UserSid), ("$day", w.Day), ("$h", w.Hour), ("$host", w.Host), ("$n", w.UserName),
                ("$p", w.Pages), ("$s", w.Seconds), ("$b", w.Blocked), ("$l", w.Last is { } l ? Ts(l) : null), ("$now", Ts(now)));
        foreach (var q in report.Searches)
            t.Exec("""
                INSERT OR IGNORE INTO web_searches (device_id, id, user_sid, user_name, day, time, engine, query)
                VALUES ($d, $id, $u, $n, $day, $t, $e, $q)
                """, ("$d", deviceId), ("$id", q.Id), ("$u", q.UserSid), ("$n", q.UserName), ("$day", q.Day), ("$t", Ts(q.Time)),
                ("$e", q.Engine), ("$q", q.Query));
        foreach (var v in report.Videos)
            t.Exec("""
                INSERT INTO web_videos (device_id, user_sid, day, kind, video_id, user_name, title, channel, artist, album, seconds, last, updated)
                VALUES ($d, $u, $day, $k, $v, $n, $t, $c, $a, $al, $s, $l, $now)
                ON CONFLICT(device_id, user_sid, day, kind, video_id) DO UPDATE SET seconds = excluded.seconds,
                    user_name = COALESCE(excluded.user_name, user_name), title = COALESCE(excluded.title, title),
                    channel = COALESCE(excluded.channel, channel), artist = COALESCE(excluded.artist, artist), album = COALESCE(excluded.album, album),
                    last = COALESCE(MAX(last, excluded.last), last, excluded.last), updated = excluded.updated
                """, ("$d", deviceId), ("$u", v.UserSid), ("$day", v.Day), ("$k", v.Kind), ("$v", v.VideoId), ("$n", v.UserName), ("$t", v.Title),
                ("$c", v.Channel), ("$a", v.Artist), ("$al", v.Album), ("$s", v.Seconds), ("$l", v.Last is { } l ? Ts(l) : null), ("$now", Ts(now)));
    });

    public List<ScreenTimeRow> ScreenUsage(string deviceId, string userSid, string fromDay, string toDay, Tx? tx = null) => With(tx, t => t.Query("""
        SELECT * FROM usage_screen WHERE device_id = $d AND user_sid = $u AND day >= $from AND day <= $to ORDER BY day, hour
        """, r => new ScreenTimeRow
        {
            Day = (string)r["day"], Hour = (int)(long)r["hour"], UserSid = (string)r["user_sid"], UserName = Str(r, "user_name"),
            Active = (long)r["active_s"], Untracked = (long)r["untracked_s"],
        }, ("$d", deviceId), ("$u", userSid), ("$from", fromDay), ("$to", toDay)));

    public List<ProgramTimeRow> ProgramUsage(string deviceId, string userSid, string fromDay, string toDay, Tx? tx = null) => With(tx, t => t.Query("""
        SELECT * FROM usage_programs WHERE device_id = $d AND user_sid = $u AND day >= $from AND day <= $to ORDER BY day, hour
        """, r => new ProgramTimeRow
        {
            Day = (string)r["day"], Hour = (int)(long)r["hour"], UserSid = (string)r["user_sid"], Path = (string)r["path"],
            Title = Str(r, "title"), Used = (long)r["used_s"], Open = (long)r["open_s"],
        }, ("$d", deviceId), ("$u", userSid), ("$from", fromDay), ("$to", toDay)));

    /// <summary>Seconds, every account together, by path.</summary>
    public Dictionary<string, long> ProgramUsedTotals(string deviceId, string sinceDay, Tx? tx = null) => With(tx, t => t.Query("""
        SELECT path, SUM(used_s) AS used FROM usage_programs WHERE device_id = $d AND day >= $since GROUP BY path
        """, r => ((string)r["path"], (long)r["used"]), ("$d", deviceId), ("$since", sinceDay))
        .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase));

    /// <summary>Its last known name and last day.</summary>
    public sealed record UsageAccount(string DeviceId, string UserSid, string? UserName, string LastDay);

    public List<UsageAccount> UsageAccounts(string sinceDay, Tx? tx = null) => With(tx, t => t.Query("""
        SELECT device_id, user_sid, MAX(user_name) AS user_name, MAX(day) AS last_day FROM usage_screen WHERE day >= $since
        GROUP BY device_id, user_sid
        """, r => new UsageAccount((string)r["device_id"], (string)r["user_sid"], Str(r, "user_name"), (string)r["last_day"]), ("$since", sinceDay)));

    public DateTimeOffset? UsageUpdated(string deviceId, string userSid, Tx? tx = null) => With(tx, t =>
        t.Scalar("SELECT MAX(updated) FROM usage_screen WHERE device_id = $d AND user_sid = $u", ("$d", deviceId), ("$u", userSid)) is string s ? ParseTs(s) : (DateTimeOffset?)null);

    /// <summary>yyyy-MM-dd. Web activity included.</summary>
    public int PruneUsage(string beforeDay, Tx? tx = null) => With(tx, t =>
        t.Exec("DELETE FROM usage_screen WHERE day < $d", ("$d", beforeDay)) + t.Exec("DELETE FROM usage_programs WHERE day < $d", ("$d", beforeDay)) +
        t.Exec("DELETE FROM web_sites WHERE day < $d", ("$d", beforeDay)) + t.Exec("DELETE FROM web_searches WHERE day < $d", ("$d", beforeDay)) +
        t.Exec("DELETE FROM web_videos WHERE day < $d", ("$d", beforeDay)));

    public static string NewId(string prefix)
    {
        const string alphabet = "abcdefghijkmnpqrstuvwxyz23456789";
        var chars = new char[12];
        for (int i = 0; i < chars.Length; i++) chars[i] = alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(alphabet.Length)];
        return prefix + "_" + new string(chars);
    }
}
