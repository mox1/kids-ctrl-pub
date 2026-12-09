using KidsCtrl.Shared;
using Microsoft.Data.Sqlite;

namespace KidsCtrl.Agent.Core;

/// <summary>Protects secrets at rest (the device token). On Windows: DPAPI under the service's SYSTEM account.</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

/// <summary>No protection: tests, and platforms without DPAPI.</summary>
public sealed class PlainProtector : ISecretProtector
{
    public byte[] Protect(byte[] data) => data;
    public byte[] Unprotect(byte[] data) => data;
}

/// <summary>Who this PC is, and how to reach and trust its server.</summary>
public sealed class Registration
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string ServerUrl { get; set; } = "";
    /// <summary>Base64 SHA-256 of the server's HTTPS key. Null when its certificate is publicly trusted.</summary>
    public string? ServerKeyPin { get; set; }
    public string Token { get; set; } = "";
    public string PolicyPublicKey { get; set; } = "";
    public string PolicyKeyId { get; set; } = "";
    public DateTimeOffset RegisteredAt { get; set; }
}

public sealed class OutboxItem
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public string Payload { get; set; } = "";
    public int Attempts { get; set; }
}

/// <summary>From the click until the answer reaches the child.</summary>
public sealed class LocalRequest
{
    public string Id { get; set; } = "";
    public string BlockId { get; set; } = "";
    public uint SessionId { get; set; }
    public string? UserSid { get; set; }
    public LocalRequestState State { get; set; } = LocalRequestState.Sending;
    public string? Message { get; set; }
    /// <summary>For approvals: the policy revision to apply before the child is told.</summary>
    public long? Revision { get; set; }
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset Updated { get; set; }
    public UnblockRequest Request { get; set; } = new();
    public string? AppUserModelId { get; set; }
    /// <summary>For an approved YouTube ask: video or channel.</summary>
    public string? Allowed { get; set; }
    /// <summary>Allowed until then ("until downtime"), without a rule.</summary>
    public DateTimeOffset? Until { get; set; }

    public YouTubeAskState ToAskState() => new()
    {
        RequestId = Id, VideoId = Request.YouTube?.VideoId ?? "", ChannelKey = Request.YouTube?.ChannelKey, ChannelName = Request.YouTube?.ChannelName,
        Title = Request.YouTube?.Title, Scope = Request.YouTube?.Scope ?? YouTubeAsk.ScopeVideo, State = State, Allowed = Allowed, Message = Message,
        Created = Created, Updated = Updated,
    };

    public RequestUpdate ToUpdate() => new()
    {
        BlockId = BlockId, RequestId = Id, State = State, Message = Message, Path = Request.Program.Path,
        DisplayName = Request.Program.Title, AppUserModelId = AppUserModelId, Until = Until, OnPc = Request.AllowedOnPcUntil != null,
    };
}

/// <summary>
/// An allowed installer (DESIGN.md §5, "What an allowed installer installs"). The agent uses its own copy of the rules
/// from the first program it finds until the policy in force carries the install's final rules. Then the policy decides,
/// so a parent who deletes them is obeyed.
/// </summary>
public sealed class LocalInstall
{
    public InstallReport Report { get; set; } = new();
    /// <summary>The latest report reached the server. Another can be queued.</summary>
    public bool Sent { get; set; }
    /// <summary>As the server answered.</summary>
    public long? Revision { get; set; }
    /// <summary>The install is over and the policy carries its rules, so the agent's own copy is not used any more.</summary>
    public bool InPolicy { get; set; }
    /// <summary>The server cannot take installs, so the agent's own copy stays in force.</summary>
    public bool ServerRefused { get; set; }

    public bool Ended => Report.Ended != null;
    /// <summary>The agent's own copy decides, together with the policy's rules.</summary>
    public bool RulesInForce => !InPolicy && Report.Rules.Count > 0;
}

/// <summary>A closed program, kept so that the tray can show it and "Ask parents" can refer to it.</summary>
public sealed class BlockRecord
{
    public BlockNotice Notice { get; set; } = new();
    public uint SessionId { get; set; }
    public string? UserSid { get; set; }
    public string? UserName { get; set; }
    public string? RuleId { get; set; }
    public string? RuleText { get; set; }
    /// <summary>For the request the parent will see.</summary>
    public InventoryItem Program { get; set; } = new();
    /// <summary>The parent process, when it could be read.</summary>
    public InventoryItem? StartedBy { get; set; }
}

/// <summary>
/// agent.db in the protected data folder: the only place the agent caches anything. Connections stay open for the
/// service's life, so Windows refuses to delete or replace the file meanwhile. Writes use one connection. The guard's
/// identity lookups use a second, so a long scan write never delays a decision (WAL).
/// </summary>
public sealed class AgentStore : IDisposable
{
    readonly SqliteConnection _c;
    readonly SqliteConnection _lookup;
    readonly ISecretProtector _protector;
    readonly object _lock = new();
    readonly object _lookupLock = new();

    public string FilePath { get; }

    public AgentStore(string path, ISecretProtector protector)
    {
        FilePath = path;
        _protector = protector;
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        _c = new SqliteConnection(cs);
        _lookup = new SqliteConnection(cs);
        try
        {
            _c.Open();
            Exec("PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;");
            Migrate();
            _lookup.Open();
            using var cmd = _lookup.CreateCommand();
            cmd.CommandText = "PRAGMA busy_timeout = 5000;";
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // Close the file, so that a caller can move a damaged database aside.
            _lookup.Dispose();
            _c.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_lookupLock) _lookup.Dispose();
        lock (_lock) _c.Dispose();
    }

    static readonly string[] Migrations =
    [
        """
        CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
        CREATE TABLE policy (id INTEGER PRIMARY KEY CHECK (id = 1), envelope_json TEXT NOT NULL, revision INTEGER NOT NULL, stored TEXT NOT NULL);
        CREATE TABLE outbox (id INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL, payload TEXT NOT NULL, created TEXT NOT NULL,
                             attempts INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE requests (id TEXT PRIMARY KEY, block_id TEXT NOT NULL, session_id INTEGER NOT NULL, user_sid TEXT, path TEXT NOT NULL,
                               state TEXT NOT NULL, json TEXT NOT NULL, created TEXT NOT NULL, updated TEXT NOT NULL);
        CREATE TABLE blocks (id TEXT PRIMARY KEY, time TEXT NOT NULL, session_id INTEGER NOT NULL, user_sid TEXT, json TEXT NOT NULL);
        CREATE INDEX blocks_by_time ON blocks (time);
        -- Everything the scanner found. Doubles as the signature cache: an entry is reused while size and time match.
        CREATE TABLE inventory (path TEXT PRIMARY KEY COLLATE NOCASE, size INTEGER NOT NULL, mtime TEXT, item_json TEXT NOT NULL,
                                first_seen TEXT NOT NULL, last_seen TEXT NOT NULL);
        """,
        """
        -- Whether the server has the row's current description. Rows from before this column were all reported.
        ALTER TABLE inventory ADD COLUMN reported INTEGER NOT NULL DEFAULT 1;
        -- Event de-duplication (EventFolder): the first event per key and window was sent; repeats are counted here
        -- and sent as one follow-up event when the window closes.
        CREATE TABLE event_folds (key TEXT PRIMARY KEY, window_end TEXT NOT NULL, count INTEGER NOT NULL, event_json TEXT NOT NULL);
        """,
        """
        -- Screen time and program time (UsageTracker), per hour of the PC's local time, in milliseconds. dirty = the
        -- server doesn't have the row's current totals yet.
        CREATE TABLE usage_screen (day TEXT NOT NULL, hour INTEGER NOT NULL, user_sid TEXT NOT NULL COLLATE NOCASE, user_name TEXT,
                                   active_ms INTEGER NOT NULL DEFAULT 0, untracked_ms INTEGER NOT NULL DEFAULT 0,
                                   dirty INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (day, hour, user_sid));
        CREATE TABLE usage_programs (day TEXT NOT NULL, hour INTEGER NOT NULL, user_sid TEXT NOT NULL COLLATE NOCASE,
                                     path TEXT NOT NULL COLLATE NOCASE, title TEXT,
                                     used_ms INTEGER NOT NULL DEFAULT 0, open_ms INTEGER NOT NULL DEFAULT 0,
                                     dirty INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (day, hour, user_sid, path));
        CREATE INDEX usage_screen_dirty ON usage_screen (dirty) WHERE dirty = 1;
        CREATE INDEX usage_programs_dirty ON usage_programs (dirty) WHERE dirty = 1;
        """,
        """
        -- Downtime: unlocks given on the PC with the parents' unlock password, and the audio the downtime screen muted
        -- in each session (so it is unmuted afterwards, even by a restarted screen). Requests get a kind: program or unlock.
        CREATE TABLE downtime_grants (id TEXT PRIMARY KEY, created TEXT NOT NULL, until TEXT NOT NULL, json TEXT NOT NULL);
        CREATE TABLE downtime_muted (session_id INTEGER NOT NULL, audio_session TEXT NOT NULL, PRIMARY KEY (session_id, audio_session));
        ALTER TABLE requests ADD COLUMN kind TEXT NOT NULL DEFAULT 'program';
        """,
        """
        -- YouTube videos and channels a parent allowed on the PC with the unlock password (key: "video:<id>" or
        -- "channel:<key>"), allowed at once and kept until the policy carries them. Requests of kind 'youtube' keep the
        -- video ID in path.
        CREATE TABLE youtube_grants (key TEXT PRIMARY KEY, scope TEXT NOT NULL, json TEXT NOT NULL, created TEXT NOT NULL);
        """,
        """
        -- Installers the parent allowed and what they installed (LocalInstall), with the rules the agent applies itself
        -- until the policy carries them.
        CREATE TABLE installs (id TEXT PRIMARY KEY, json TEXT NOT NULL, created TEXT NOT NULL, updated TEXT NOT NULL);
        """,
        """
        -- Web activity from the Firefox extension (children only), per hour of the PC's local time, and the searches;
        -- dirty / sent = whether the server has the row. site_verdicts: the category filter's answers (blocked or not)
        -- per site and filter version, kept 24 hours (CategoryFilter.KeepAnswers).
        CREATE TABLE web_sites (day TEXT NOT NULL, hour INTEGER NOT NULL, user_sid TEXT NOT NULL COLLATE NOCASE, user_name TEXT,
                                host TEXT NOT NULL, pages INTEGER NOT NULL DEFAULT 0, seconds INTEGER NOT NULL DEFAULT 0,
                                blocked INTEGER NOT NULL DEFAULT 0, dirty INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (day, hour, user_sid, host));
        CREATE INDEX web_sites_dirty ON web_sites (dirty) WHERE dirty = 1;
        CREATE TABLE web_searches (id TEXT PRIMARY KEY, time TEXT NOT NULL, day TEXT NOT NULL, user_sid TEXT NOT NULL, user_name TEXT,
                                   engine TEXT NOT NULL, query TEXT NOT NULL, sent INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX web_searches_unsent ON web_searches (sent) WHERE sent = 0;
        CREATE TABLE site_verdicts (host TEXT NOT NULL, version TEXT NOT NULL, blocked INTEGER NOT NULL, checked TEXT NOT NULL,
                                    PRIMARY KEY (host, version));
        """,
        """
        -- When the child was last on each site in the hour (for the Web activity tab's "Last visited").
        ALTER TABLE web_sites ADD COLUMN last TEXT;
        """,
        """
        -- YouTube videos and YouTube Music songs a child played (the Firefox extension), each day's total per account;
        -- dirty = the server doesn't have the row's total yet.
        CREATE TABLE web_videos (day TEXT NOT NULL, user_sid TEXT NOT NULL COLLATE NOCASE, user_name TEXT, kind TEXT NOT NULL,
                                 video_id TEXT NOT NULL, title TEXT, channel TEXT, artist TEXT, album TEXT,
                                 seconds INTEGER NOT NULL DEFAULT 0, last TEXT, dirty INTEGER NOT NULL DEFAULT 1,
                                 PRIMARY KEY (day, user_sid, kind, video_id));
        CREATE INDEX web_videos_dirty ON web_videos (dirty) WHERE dirty = 1;
        """,
        """
        -- The USN of a file in a folder a user can write to, read before the file was described: part of the identity
        -- cache's key there, since a user can rewrite such a file and set its time back.
        ALTER TABLE inventory ADD COLUMN usn INTEGER;
        """,
        // Files with wType 0 version strings (WiX: vcredist and Burn bundles) lacked a company and original name. Read them again.
        """
        UPDATE inventory SET mtime = NULL
        WHERE json_extract(item_json, '$.companyName') IS NULL AND json_extract(item_json, '$.originalFileName') IS NULL
          AND json_extract(item_json, '$.fileVersion') IS NOT NULL;
        """,
        """
        -- Time limits (0.25): each child's time per category and day on the limits' clock (LimitRules.Zone), and extra
        -- time a parent gave on the PC with the unlock password. Requests of kind 'time' keep the category ID in path.
        CREATE TABLE limit_usage (day TEXT NOT NULL, user_sid TEXT NOT NULL COLLATE NOCASE, category TEXT NOT NULL,
                                  used_ms INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (day, user_sid, category));
        CREATE TABLE limit_grants (id TEXT PRIMARY KEY, day TEXT NOT NULL, user_sid TEXT NOT NULL COLLATE NOCASE, category TEXT NOT NULL,
                                   minutes INTEGER NOT NULL, created TEXT NOT NULL);
        """,
    ];

    void Migrate()
    {
        Exec("CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL)");
        var current = Convert.ToInt32(Scalar("SELECT COALESCE(MAX(version), 0) FROM schema_version"));
        for (int i = current; i < Migrations.Length; i++)
        {
            lock (_lock)
            {
                using var tx = _c.BeginTransaction();
                using (var cmd = _c.CreateCommand()) { cmd.Transaction = tx; cmd.CommandText = Migrations[i]; cmd.ExecuteNonQuery(); }
                using (var cmd = _c.CreateCommand()) { cmd.Transaction = tx; cmd.CommandText = $"INSERT INTO schema_version VALUES ({i + 1})"; cmd.ExecuteNonQuery(); }
                tx.Commit();
            }
        }
    }

    // ------------------------------------------------------------------ plumbing

    SqliteCommand Cmd(string sql, (string, object?)[] args)
    {
        var cmd = _c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    int Exec(string sql, params (string, object?)[] args)
    {
        lock (_lock) { using var cmd = Cmd(sql, args); return cmd.ExecuteNonQuery(); }
    }

    object? Scalar(string sql, params (string, object?)[] args)
    {
        lock (_lock)
        {
            using var cmd = Cmd(sql, args);
            var v = cmd.ExecuteScalar();
            return v is DBNull ? null : v;
        }
    }

    List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        lock (_lock)
        {
            using var cmd = Cmd(sql, args);
            using var r = cmd.ExecuteReader();
            var list = new List<T>();
            while (r.Read()) list.Add(map(r));
            return list;
        }
    }

    static string Ts(DateTimeOffset t) => Timestamps.ToText(t);
    static DateTimeOffset ParseTs(string s) => Timestamps.Parse(s);

    // ------------------------------------------------------------------ meta and registration

    public string? GetMeta(string key) => Scalar("SELECT value FROM meta WHERE key = $k", ("$k", key)) as string;

    public void SetMeta(string key, string? value)
    {
        if (value is null) Exec("DELETE FROM meta WHERE key = $k", ("$k", key));
        else Exec("INSERT INTO meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ("$k", key), ("$v", value));
    }

    public Registration? GetRegistration()
    {
        var json = GetMeta("registration");
        if (json is null) return null;
        var reg = KcJson.Deserialize<Registration>(json);
        if (reg is null) return null;
        var protectedToken = GetMeta("token");
        reg.Token = protectedToken is null ? "" : System.Text.Encoding.UTF8.GetString(_protector.Unprotect(Convert.FromBase64String(protectedToken)));
        return reg;
    }

    public void SaveRegistration(Registration reg)
    {
        var token = reg.Token;
        reg.Token = "";
        try
        {
            SetMeta("registration", KcJson.Serialize(reg));
            SetMeta("token", Convert.ToBase64String(_protector.Protect(System.Text.Encoding.UTF8.GetBytes(token))));
        }
        finally { reg.Token = token; }
    }

    /// <summary>A new pairing replaces it. The last policy stays, so enforcement continues.</summary>
    public void ClearRegistration()
    {
        SetMeta("registration", null);
        SetMeta("token", null);
        SetMeta("tray_off", null);   // the tray's Disable/Enable was for the server this PC leaves
        Exec("DELETE FROM outbox");
    }

    // ------------------------------------------------------------------ policy

    public (SignedPolicy Envelope, long Revision)? GetPolicy()
    {
        var rows = Query("SELECT envelope_json, revision FROM policy WHERE id = 1", r => ((string)r["envelope_json"], (long)r["revision"]));
        if (rows.Count == 0) return null;
        return (SignedPolicy.Parse(rows[0].Item1), rows[0].Item2);
    }

    /// <summary>Exactly as the server signed it. It is verified again on every load.</summary>
    public void SavePolicy(SignedPolicy envelope, long revision) => Exec("""
        INSERT INTO policy (id, envelope_json, revision, stored) VALUES (1, $e, $r, $now)
        ON CONFLICT(id) DO UPDATE SET envelope_json = excluded.envelope_json, revision = excluded.revision, stored = excluded.stored
        """, ("$e", envelope.ToJson()), ("$r", revision), ("$now", Ts(DateTimeOffset.UtcNow)));

    public void ClearPolicy() => Exec("DELETE FROM policy");

    // ------------------------------------------------------------------ outbox

    public long Enqueue(string kind, string payload) => Convert.ToInt64(Scalar(
        "INSERT INTO outbox (kind, payload, created) VALUES ($k, $p, $now) RETURNING id",
        ("$k", kind), ("$p", payload), ("$now", Ts(DateTimeOffset.UtcNow))));

    public List<OutboxItem> PeekOutbox(int max) => Query("SELECT id, kind, payload, attempts FROM outbox ORDER BY id LIMIT $n",
        r => new OutboxItem { Id = (long)r["id"], Kind = (string)r["kind"], Payload = (string)r["payload"], Attempts = (int)(long)r["attempts"] },
        ("$n", max));

    public int OutboxCount() => Convert.ToInt32(Scalar("SELECT COUNT(*) FROM outbox"));

    public void RemoveOutbox(IEnumerable<long> ids)
    {
        foreach (var id in ids) Exec("DELETE FROM outbox WHERE id = $id", ("$id", id));
    }

    /// <summary>Returns the total.</summary>
    public int CountOutboxAttempt(long id) =>
        Convert.ToInt32(Scalar("UPDATE outbox SET attempts = attempts + 1 WHERE id = $id RETURNING attempts", ("$id", id)) ?? 0);

    public void RemoveOutboxKind(string kind) => Exec("DELETE FROM outbox WHERE kind = $k", ("$k", kind));

    /// <summary>For long offline times: drops the oldest.</summary>
    public void TrimOutboxEvents(int keep) => TrimOutboxKind("event", keep);

    public void TrimOutboxKind(string kind, int keep) => Exec("""
        DELETE FROM outbox WHERE kind = $k AND id NOT IN (SELECT id FROM outbox WHERE kind = $k ORDER BY id DESC LIMIT $n)
        """, ("$k", kind), ("$n", keep));

    public List<OutboxItem> OutboxOfKind(string kind) => Query("SELECT id, kind, payload, attempts FROM outbox WHERE kind = $k ORDER BY id",
        r => new OutboxItem { Id = (long)r["id"], Kind = (string)r["kind"], Payload = (string)r["payload"], Attempts = (int)(long)r["attempts"] },
        ("$k", kind));

    // ------------------------------------------------------------------ unblock requests
    // The state column holds LocalRequestState names as KcJson writes them: 'sending', 'waiting', 'approving'...

    public void SaveRequest(LocalRequest r)
    {
        r.Updated = DateTimeOffset.UtcNow;
        Exec("""
            INSERT INTO requests (id, block_id, session_id, user_sid, path, state, json, created, updated, kind)
            VALUES ($id, $b, $s, $u, $p, $st, $j, $c, $up, $k)
            ON CONFLICT(id) DO UPDATE SET state = excluded.state, json = excluded.json, updated = excluded.updated
            """, ("$id", r.Id), ("$b", r.BlockId), ("$s", (long)r.SessionId), ("$u", r.UserSid),
            ("$p", r.Request.IsYouTube ? r.Request.YouTube?.VideoId ?? "" : r.Request.IsTime ? r.Request.Limit?.CategoryId ?? "" : r.Request.Program.Path),
            ("$st", KcJson.EnumName(r.State)), ("$j", KcJson.Serialize(r)), ("$c", Ts(r.Created)), ("$up", Ts(r.Updated)),
            ("$k", r.Request.IsUnlock ? RequestKinds.Unlock : r.Request.IsYouTube ? RequestKinds.YouTube : r.Request.IsTime ? RequestKinds.Time : RequestKinds.Program));
    }

    /// <summary>Answered or not.</summary>
    public LocalRequest? LatestTimeRequest(string categoryId, string? userSid, DateTimeOffset since) => Query("""
        SELECT json FROM requests WHERE kind = 'time' AND path = $p AND COALESCE(user_sid, '') = COALESCE($u, '') AND created >= $t
        ORDER BY created DESC LIMIT 1
        """, MapRequest, ("$p", categoryId), ("$u", userSid), ("$t", Ts(since))).FirstOrDefault();

    static LocalRequest MapRequest(SqliteDataReader r) => KcJson.Deserialize<LocalRequest>((string)r["json"])!;

    public LocalRequest? GetRequest(string id) => Query("SELECT json FROM requests WHERE id = $id", MapRequest, ("$id", id)).FirstOrDefault();

    /// <summary>So that repeated clicks do not pester the parents.</summary>
    public LocalRequest? FindOpenRequest(string path, string? userSid) => Query("""
        SELECT json FROM requests WHERE kind = 'program' AND path = $p COLLATE NOCASE AND COALESCE(user_sid, '') = COALESCE($u, '')
        AND state IN ('sending', 'waiting') ORDER BY created DESC LIMIT 1
        """, MapRequest, ("$p", path), ("$u", userSid)).FirstOrDefault();

    /// <summary>Answered or not.</summary>
    public LocalRequest? LatestUnlockRequest(string? userSid) => Query("""
        SELECT json FROM requests WHERE kind = 'unlock' AND COALESCE(user_sid, '') = COALESCE($u, '') ORDER BY created DESC LIMIT 1
        """, MapRequest, ("$u", userSid)).FirstOrDefault();

    /// <summary>So that repeated clicks do not pester the parents.</summary>
    public LocalRequest? FindOpenYouTubeRequest(string videoId, string? userSid) => Query("""
        SELECT json FROM requests WHERE kind = 'youtube' AND path = $p AND COALESCE(user_sid, '') = COALESCE($u, '')
        AND state IN ('sending', 'waiting') ORDER BY created DESC LIMIT 1
        """, MapRequest, ("$p", videoId), ("$u", userSid)).FirstOrDefault();

    /// <summary>Newest first, as the extension shows them.</summary>
    public List<LocalRequest> RecentYouTubeRequests(string? userSid, DateTimeOffset since, int max = 50) => Query("""
        SELECT json FROM requests WHERE kind = 'youtube' AND COALESCE(user_sid, '') = COALESCE($u, '') AND updated >= $t
        ORDER BY created DESC LIMIT $n
        """, MapRequest, ("$u", userSid), ("$t", Ts(since)), ("$n", max));

    public List<LocalRequest> OpenRequests() =>
        Query("SELECT json FROM requests WHERE state IN ('sending', 'waiting') ORDER BY created", MapRequest);

    /// <summary>Approved requests whose policy revision has not arrived yet.</summary>
    public List<LocalRequest> RequestsAwaitingPolicy() =>
        Query("SELECT json FROM requests WHERE state = 'approving' ORDER BY created", MapRequest);

    public List<LocalRequest> RecentRequests(uint sessionId, int max) =>
        Query("SELECT json FROM requests WHERE session_id = $s ORDER BY created DESC LIMIT $n", MapRequest, ("$s", (long)sessionId), ("$n", max));

    /// <summary>Sending, waiting or approving.</summary>
    public List<LocalRequest> UnfinishedRequests() =>
        Query("SELECT json FROM requests WHERE state IN ('sending', 'waiting', 'approving') ORDER BY created", MapRequest);

    /// <summary>Unfinished requests are kept.</summary>
    public void PruneRequests(TimeSpan olderThan) =>
        Exec("DELETE FROM requests WHERE state NOT IN ('sending', 'waiting', 'approving') AND updated < $t", ("$t", Ts(DateTimeOffset.UtcNow - olderThan)));

    // ------------------------------------------------------------------ blocks

    public void SaveBlock(BlockRecord b) => Exec("""
        INSERT INTO blocks (id, time, session_id, user_sid, json) VALUES ($id, $t, $s, $u, $j)
        ON CONFLICT(id) DO UPDATE SET json = excluded.json
        """, ("$id", b.Notice.BlockId), ("$t", Ts(b.Notice.Time)), ("$s", (long)b.SessionId), ("$u", b.UserSid), ("$j", KcJson.Serialize(b)));

    public BlockRecord? GetBlock(string id) =>
        Query("SELECT json FROM blocks WHERE id = $id", r => KcJson.Deserialize<BlockRecord>((string)r["json"])!, ("$id", id)).FirstOrDefault();

    public List<BlockRecord> RecentBlocks(uint sessionId, int max) => Query("SELECT json FROM blocks WHERE session_id = $s ORDER BY time DESC LIMIT $n",
        r => KcJson.Deserialize<BlockRecord>((string)r["json"])!, ("$s", (long)sessionId), ("$n", max));

    public void PruneBlocks(TimeSpan olderThan) =>
        Exec("DELETE FROM blocks WHERE time < $t", ("$t", Ts(DateTimeOffset.UtcNow - olderThan)));

    // ------------------------------------------------------------------ inventory and identity cache

    /// <summary>Its description, the file size and time it was made from, and whether the server has it.</summary>
    public sealed record CachedProgram(InventoryItem Item, long Size, string? Mtime, DateTimeOffset FirstSeen, bool Reported);

    public Dictionary<string, CachedProgram> LoadInventory() => Query("SELECT path, size, mtime, item_json, first_seen, reported FROM inventory",
        r => new CachedProgram(KcJson.Deserialize<InventoryItem>((string)r["item_json"])!, (long)r["size"], r["mtime"] as string,
            ParseTs((string)r["first_seen"]), (long)r["reported"] != 0))
        .ToDictionary(c => c.Item.Path, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The identity cache: the stored description if the file has the same size, modification time and USN, so its
    /// signature need not be checked again. Null: no match.
    /// </summary>
    public InventoryItem? TryGetCached(string path, long size, DateTimeOffset modified, long? usn = null)
    {
        lock (_lookupLock)
        {
            using var cmd = _lookup.CreateCommand();
            cmd.CommandText = "SELECT item_json FROM inventory WHERE path = $p AND size = $s AND mtime = $m AND usn IS $u";
            cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$s", size);
            cmd.Parameters.AddWithValue("$m", Ts(modified));
            cmd.Parameters.AddWithValue("$u", (object?)usn ?? DBNull.Value);
            return cmd.ExecuteScalar() is string json ? KcJson.Deserialize<InventoryItem>(json) : null;
        }
    }

    /// <summary>
    /// In batches, so the store lock is never held long. <paramref name="reported"/>: they go in the full report being
    /// queued now. Otherwise new and changed rows wait for the next report. <paramref name="usn"/>: read before the item
    /// was described (one item, <see cref="TryGetCached"/>).
    /// </summary>
    public void UpsertInventory(IEnumerable<InventoryItem> items, bool reported, long? usn = null)
    {
        var now = Ts(DateTimeOffset.UtcNow);
        foreach (var chunk in items.Chunk(200))
        {
            lock (_lock)
            {
                using var tx = _c.BeginTransaction();
                foreach (var i in chunk)
                {
                    using var cmd = Cmd("""
                        INSERT INTO inventory (path, size, mtime, item_json, first_seen, last_seen, reported, usn) VALUES ($p, $s, $m, $j, $now, $now, $r, $u)
                        ON CONFLICT(path) DO UPDATE SET
                            reported = CASE WHEN excluded.reported = 1 THEN 1
                                            WHEN inventory.size = excluded.size AND inventory.mtime IS excluded.mtime THEN inventory.reported
                                            ELSE 0 END,
                            size = excluded.size, mtime = excluded.mtime, item_json = excluded.item_json, last_seen = excluded.last_seen, usn = excluded.usn
                        """, [("$p", i.Path), ("$s", i.Size), ("$m", i.Modified is null ? null : Ts(i.Modified.Value)), ("$j", KcJson.Serialize(i)),
                              ("$now", now), ("$r", reported ? 1 : 0), ("$u", usn)]);
                    cmd.Transaction = tx;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
    }

    /// <summary>Not on the server yet, or with an older description there.</summary>
    public List<InventoryItem> UnreportedItems() =>
        Query("SELECT item_json FROM inventory WHERE reported = 0", r => KcJson.Deserialize<InventoryItem>((string)r["item_json"])!);

    public void MarkReported(IEnumerable<string> paths) => InBatches(paths, "UPDATE inventory SET reported = 1 WHERE path = $p");

    /// <summary>The same file, newly tagged. Sent with the next report.</summary>
    public void UpdateInventoryItem(InventoryItem item) =>
        Exec("UPDATE inventory SET item_json = $j, reported = 0 WHERE path = $p", ("$j", KcJson.Serialize(item)), ("$p", item.Path));

    /// <summary>
    /// Newest first, each with its stored JSON for <see cref="SetSha1"/>. Store packages are folders, so they get none.
    /// </summary>
    public List<(InventoryItem Item, string Json)> UnhashedItems() => Query("""
        SELECT item_json FROM inventory
        WHERE json_extract(item_json, '$.sha1') IS NULL AND json_extract(item_json, '$.source') IS NOT 'package'
        ORDER BY first_seen DESC, rowid DESC
        """, r => { var json = (string)r["item_json"]; return (KcJson.Deserialize<InventoryItem>(json)!, json); });

    /// <summary>
    /// Adds the hash for the next report, unless the description changed after <paramref name="json"/> was read. Returns
    /// whether it was added.
    /// </summary>
    public bool SetSha1(string path, string json, string sha1)
    {
        var item = KcJson.Deserialize<InventoryItem>(json)!;
        item.Sha1 = sha1;
        return Exec("UPDATE inventory SET item_json = $j, reported = 0 WHERE path = $p AND item_json = $old",
            ("$j", KcJson.Serialize(item)), ("$p", path), ("$old", json)) > 0;
    }

    public void RemoveInventory(IEnumerable<string> paths) => InBatches(paths, "DELETE FROM inventory WHERE path = $p");

    void InBatches(IEnumerable<string> paths, string sql)
    {
        foreach (var chunk in paths.Chunk(200))
        {
            lock (_lock)
            {
                using var tx = _c.BeginTransaction();
                foreach (var p in chunk)
                {
                    using var cmd = Cmd(sql, [("$p", p)]);
                    cmd.Transaction = tx;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
    }

    /// <summary>What an install can have brought.</summary>
    public List<InventoryItem> InventorySince(DateTimeOffset since) =>
        Query("SELECT item_json FROM inventory WHERE first_seen >= $t", r => KcJson.Deserialize<InventoryItem>((string)r["item_json"])!, ("$t", Ts(since)));

    // ------------------------------------------------------------------ installs the parent allowed

    public void SaveInstall(LocalInstall i) => Exec("""
        INSERT INTO installs (id, json, created, updated) VALUES ($id, $j, $now, $now)
        ON CONFLICT(id) DO UPDATE SET json = excluded.json, updated = excluded.updated
        """, ("$id", i.Report.Id), ("$j", KcJson.Serialize(i)), ("$now", Ts(DateTimeOffset.UtcNow)));

    public LocalInstall? GetInstall(string id) =>
        Query("SELECT json FROM installs WHERE id = $id", r => KcJson.Deserialize<LocalInstall>((string)r["json"])!, ("$id", id)).FirstOrDefault();

    public List<LocalInstall> Installs() =>
        Query("SELECT json FROM installs ORDER BY created", r => KcJson.Deserialize<LocalInstall>((string)r["json"])!);

    /// <summary>Installs that ended long ago and that the policy carries, or that brought nothing.</summary>
    public void PruneInstalls(DateTimeOffset endedBefore)
    {
        foreach (var i in Installs().Where(i => (i.InPolicy || i.Report.Rules.Count == 0) && i.Report.Ended < endedBefore))
            Exec("DELETE FROM installs WHERE id = $id", ("$id", i.Report.Id));
    }

    public int InventoryCount() => Convert.ToInt32(Scalar("SELECT COUNT(*) FROM inventory"));

    // ------------------------------------------------------------------ event de-duplication (EventFolder)

    /// <summary>The first event (already sent) and how often it happened in the window.</summary>
    public sealed record EventFold(string Key, DateTimeOffset WindowEnd, int Count, AgentEvent First);

    static EventFold MapFold(SqliteDataReader r) => new((string)r["key"], ParseTs((string)r["window_end"]), (int)(long)r["count"],
        KcJson.Deserialize<AgentEvent>((string)r["event_json"])!);

    public EventFold? GetFold(string key) =>
        Query("SELECT key, window_end, count, event_json FROM event_folds WHERE key = $k", MapFold, ("$k", key)).FirstOrDefault();

    /// <summary>Replaces a closed window.</summary>
    public void StartFold(string key, DateTimeOffset windowEnd, AgentEvent first) => Exec("""
        INSERT INTO event_folds (key, window_end, count, event_json) VALUES ($k, $w, 1, $j)
        ON CONFLICT(key) DO UPDATE SET window_end = excluded.window_end, count = 1, event_json = excluded.event_json
        """, ("$k", key), ("$w", Ts(windowEnd)), ("$j", KcJson.Serialize(first)));

    public void CountInFold(string key) => Exec("UPDATE event_folds SET count = count + 1 WHERE key = $k", ("$k", key));

    public List<EventFold> TakeClosedFolds(DateTimeOffset now) =>
        Query("DELETE FROM event_folds WHERE window_end <= $now RETURNING key, window_end, count, event_json", MapFold, ("$now", Ts(now)));

    // ------------------------------------------------------------------ screen time and program time (UsageTracker)

    /// <summary>In one hour of the PC's local time: a credit to add, or the stored total.</summary>
    public sealed record ScreenUsage(string Day, int Hour, string UserSid, string? UserName, long ActiveMs, long UntrackedMs);

    /// <summary>In one hour, for the account that ran it: a credit to add, or the stored total.</summary>
    public sealed record ProgramUsage(string Day, int Hour, string UserSid, string Path, string? Title, long UsedMs, long OpenMs);

    /// <summary>One transaction. Touched rows become dirty (the server's copy is behind).</summary>
    public void AddUsage(IReadOnlyCollection<ScreenUsage> screen, IReadOnlyCollection<ProgramUsage> programs)
    {
        if (screen.Count == 0 && programs.Count == 0) return;
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            foreach (var s in screen)
            {
                using var cmd = Cmd("""
                    INSERT INTO usage_screen (day, hour, user_sid, user_name, active_ms, untracked_ms, dirty) VALUES ($d, $h, $u, $n, $a, $x, 1)
                    ON CONFLICT(day, hour, user_sid) DO UPDATE SET active_ms = active_ms + excluded.active_ms,
                        untracked_ms = untracked_ms + excluded.untracked_ms, user_name = COALESCE(excluded.user_name, user_name), dirty = 1
                    """, [("$d", s.Day), ("$h", s.Hour), ("$u", s.UserSid), ("$n", s.UserName), ("$a", s.ActiveMs), ("$x", s.UntrackedMs)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            foreach (var p in programs)
            {
                using var cmd = Cmd("""
                    INSERT INTO usage_programs (day, hour, user_sid, path, title, used_ms, open_ms, dirty) VALUES ($d, $h, $u, $p, $t, $used, $open, 1)
                    ON CONFLICT(day, hour, user_sid, path) DO UPDATE SET used_ms = used_ms + excluded.used_ms,
                        open_ms = open_ms + excluded.open_ms, title = COALESCE(excluded.title, title), dirty = 1
                    """, [("$d", p.Day), ("$h", p.Hour), ("$u", p.UserSid), ("$p", p.Path), ("$t", p.Title), ("$used", p.UsedMs), ("$open", p.OpenMs)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    static ScreenUsage MapScreen(SqliteDataReader r) => new((string)r["day"], (int)(long)r["hour"], (string)r["user_sid"], r["user_name"] as string,
        (long)r["active_ms"], (long)r["untracked_ms"]);

    static ProgramUsage MapProgram(SqliteDataReader r) => new((string)r["day"], (int)(long)r["hour"], (string)r["user_sid"], (string)r["path"],
        r["title"] as string, (long)r["used_ms"], (long)r["open_ms"]);

    /// <summary>Oldest first, at most <paramref name="max"/> of each kind.</summary>
    public (List<ScreenUsage> Screen, List<ProgramUsage> Programs) DirtyUsage(int max) => (
        Query("SELECT * FROM usage_screen WHERE dirty = 1 ORDER BY day, hour LIMIT $n", MapScreen, ("$n", max)),
        Query("SELECT * FROM usage_programs WHERE dirty = 1 ORDER BY day, hour LIMIT $n", MapProgram, ("$n", max)));

    /// <summary>
    /// A row counted again since it was read stays dirty, so its newer total goes with the next report.
    /// </summary>
    public void MarkUsageSent(IReadOnlyCollection<ScreenUsage> screen, IReadOnlyCollection<ProgramUsage> programs)
    {
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            foreach (var s in screen)
            {
                using var cmd = Cmd("""
                    UPDATE usage_screen SET dirty = 0 WHERE day = $d AND hour = $h AND user_sid = $u AND active_ms = $a AND untracked_ms = $x
                    """, [("$d", s.Day), ("$h", s.Hour), ("$u", s.UserSid), ("$a", s.ActiveMs), ("$x", s.UntrackedMs)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            foreach (var p in programs)
            {
                using var cmd = Cmd("""
                    UPDATE usage_programs SET dirty = 0 WHERE day = $d AND hour = $h AND user_sid = $u AND path = $p AND used_ms = $used AND open_ms = $open
                    """, [("$d", p.Day), ("$h", p.Hour), ("$u", p.UserSid), ("$p", p.Path), ("$used", p.UsedMs), ("$open", p.OpenMs)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public int DirtyUsageCount() => Convert.ToInt32(Scalar("""
        SELECT (SELECT COUNT(*) FROM usage_screen WHERE dirty = 1) + (SELECT COUNT(*) FROM usage_programs WHERE dirty = 1)
             + (SELECT COUNT(*) FROM web_sites WHERE dirty = 1) + (SELECT COUNT(*) FROM web_searches WHERE sent = 0)
             + (SELECT COUNT(*) FROM web_videos WHERE dirty = 1)
        """));

    /// <summary>In milliseconds: what the tray shows and what time limits count.</summary>
    public (long ActiveMs, long UntrackedMs) ScreenTime(string day, string userSid)
    {
        var row = Query("SELECT COALESCE(SUM(active_ms), 0) AS a, COALESCE(SUM(untracked_ms), 0) AS x FROM usage_screen WHERE day = $d AND user_sid = $u",
            r => ((long)r["a"], (long)r["x"]), ("$d", day), ("$u", userSid));
        return row[0];
    }

    /// <summary>All hours summed, most used first.</summary>
    public List<ProgramUsage> ProgramTime(string day, string userSid) => Query("""
        SELECT day, 0 AS hour, user_sid, path, MAX(title) AS title, SUM(used_ms) AS used_ms, SUM(open_ms) AS open_ms
        FROM usage_programs WHERE day = $d AND user_sid = $u GROUP BY path ORDER BY used_ms DESC, open_ms DESC
        """, MapProgram, ("$d", day), ("$u", userSid));

    /// <summary>yyyy-MM-dd. Only days the server has. Web activity too.</summary>
    public int PruneUsage(string beforeDay) =>
        Exec("DELETE FROM usage_screen WHERE day < $d AND dirty = 0", ("$d", beforeDay)) +
        Exec("DELETE FROM usage_programs WHERE day < $d AND dirty = 0", ("$d", beforeDay)) +
        Exec("DELETE FROM web_sites WHERE day < $d AND dirty = 0", ("$d", beforeDay)) +
        Exec("DELETE FROM web_searches WHERE day < $d AND sent = 1", ("$d", beforeDay)) +
        Exec("DELETE FROM web_videos WHERE day < $d AND dirty = 0", ("$d", beforeDay));

    // ------------------------------------------------------------------ web activity (the Firefox extension, children only)

    /// <summary>One account, one hour: a credit to add, or the stored total.</summary>
    /// <param name="Last">Null in a row kept by an older agent.</param>
    public sealed record SiteUsage(string Day, int Hour, string UserSid, string? UserName, string Host, long Pages, long Seconds, long Blocked,
        DateTimeOffset? Last = null);

    /// <summary>Kept until the server has it.</summary>
    public sealed record SearchUsage(string Id, DateTimeOffset Time, string Day, string UserSid, string? UserName, string Engine, string Query);

    /// <summary>One account, one day: a credit to add, or the stored total.</summary>
    public sealed record VideoUsage(string Day, string UserSid, string? UserName, string Kind, string VideoId, string? Title, string? Channel,
        string? Artist, string? Album, long Seconds, DateTimeOffset? Last);

    /// <summary>One transaction. Touched rows become dirty.</summary>
    public void AddWebActivity(IReadOnlyCollection<SiteUsage> sites, IReadOnlyCollection<SearchUsage> searches, IReadOnlyCollection<VideoUsage>? videos = null)
    {
        videos ??= [];
        if (sites.Count == 0 && searches.Count == 0 && videos.Count == 0) return;
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            foreach (var w in sites)
            {
                using var cmd = Cmd("""
                    INSERT INTO web_sites (day, hour, user_sid, user_name, host, pages, seconds, blocked, last, dirty) VALUES ($d, $h, $u, $n, $host, $p, $s, $b, $l, 1)
                    ON CONFLICT(day, hour, user_sid, host) DO UPDATE SET pages = pages + excluded.pages, seconds = seconds + excluded.seconds,
                        blocked = blocked + excluded.blocked, user_name = COALESCE(excluded.user_name, user_name),
                        last = COALESCE(MAX(last, excluded.last), last, excluded.last), dirty = 1
                    """, [("$d", w.Day), ("$h", w.Hour), ("$u", w.UserSid), ("$n", w.UserName), ("$host", w.Host), ("$p", w.Pages), ("$s", w.Seconds), ("$b", w.Blocked),
                        ("$l", w.Last is { } l ? Ts(l) : null)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            foreach (var q in searches)
            {
                using var cmd = Cmd("""
                    INSERT OR IGNORE INTO web_searches (id, time, day, user_sid, user_name, engine, query) VALUES ($id, $t, $d, $u, $n, $e, $q)
                    """, [("$id", q.Id), ("$t", Ts(q.Time)), ("$d", q.Day), ("$u", q.UserSid), ("$n", q.UserName), ("$e", q.Engine), ("$q", q.Query)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            // The latest title and names win, because a title can arrive a moment after the video starts.
            foreach (var v in videos)
            {
                using var cmd = Cmd("""
                    INSERT INTO web_videos (day, user_sid, user_name, kind, video_id, title, channel, artist, album, seconds, last, dirty)
                    VALUES ($d, $u, $n, $k, $v, $t, $c, $a, $al, $s, $l, 1)
                    ON CONFLICT(day, user_sid, kind, video_id) DO UPDATE SET seconds = seconds + excluded.seconds,
                        user_name = COALESCE(excluded.user_name, user_name), title = COALESCE(excluded.title, title),
                        channel = COALESCE(excluded.channel, channel), artist = COALESCE(excluded.artist, artist), album = COALESCE(excluded.album, album),
                        last = COALESCE(MAX(last, excluded.last), last, excluded.last), dirty = 1
                    """, [("$d", v.Day), ("$u", v.UserSid), ("$n", v.UserName), ("$k", v.Kind), ("$v", v.VideoId), ("$t", v.Title), ("$c", v.Channel),
                        ("$a", v.Artist), ("$al", v.Album), ("$s", v.Seconds), ("$l", v.Last is { } l ? Ts(l) : null)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    static VideoUsage MapVideo(SqliteDataReader r) => new((string)r["day"], (string)r["user_sid"], r["user_name"] as string, (string)r["kind"],
        (string)r["video_id"], r["title"] as string, r["channel"] as string, r["artist"] as string, r["album"] as string, (long)r["seconds"],
        r["last"] is string l ? ParseTs(l) : null);

    /// <summary>Oldest first.</summary>
    public List<VideoUsage> DirtyVideos(int max) =>
        Query("SELECT * FROM web_videos WHERE dirty = 1 ORDER BY day LIMIT $n", MapVideo, ("$n", max));

    /// <summary>A row played again since it was read stays dirty.</summary>
    public void MarkVideosSent(IReadOnlyCollection<VideoUsage> videos)
    {
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            foreach (var v in videos)
            {
                using var cmd = Cmd("""
                    UPDATE web_videos SET dirty = 0 WHERE day = $d AND user_sid = $u AND kind = $k AND video_id = $v AND seconds = $s
                    """, [("$d", v.Day), ("$u", v.UserSid), ("$k", v.Kind), ("$v", v.VideoId), ("$s", v.Seconds)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    static SiteUsage MapSite(SqliteDataReader r) => new((string)r["day"], (int)(long)r["hour"], (string)r["user_sid"], r["user_name"] as string,
        (string)r["host"], (long)r["pages"], (long)r["seconds"], (long)r["blocked"], r["last"] is string l ? ParseTs(l) : null);

    static SearchUsage MapSearch(SqliteDataReader r) => new((string)r["id"], ParseTs((string)r["time"]), (string)r["day"], (string)r["user_sid"],
        r["user_name"] as string, (string)r["engine"], (string)r["query"]);

    /// <summary>Oldest first, at most <paramref name="max"/> of each.</summary>
    public (List<SiteUsage> Sites, List<SearchUsage> Searches) DirtyWeb(int max) => (
        Query("SELECT * FROM web_sites WHERE dirty = 1 ORDER BY day, hour LIMIT $n", MapSite, ("$n", max)),
        Query("SELECT * FROM web_searches WHERE sent = 0 ORDER BY time LIMIT $n", MapSearch, ("$n", max)));

    /// <summary>A site row counted again since it was read stays dirty.</summary>
    public void MarkWebSent(IReadOnlyCollection<SiteUsage> sites, IReadOnlyCollection<SearchUsage> searches)
    {
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            foreach (var w in sites)
            {
                using var cmd = Cmd("""
                    UPDATE web_sites SET dirty = 0 WHERE day = $d AND hour = $h AND user_sid = $u AND host = $host
                        AND pages = $p AND seconds = $s AND blocked = $b
                    """, [("$d", w.Day), ("$h", w.Hour), ("$u", w.UserSid), ("$host", w.Host), ("$p", w.Pages), ("$s", w.Seconds), ("$b", w.Blocked)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            foreach (var q in searches)
            {
                using var cmd = Cmd("UPDATE web_searches SET sent = 1 WHERE id = $id", [("$id", q.Id)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // ------------------------------------------------------------------ the category filter's answers (CategoryFilter)

    /// <summary>Only if it was checked after <paramref name="since"/>.</summary>
    public bool? SiteVerdict(string host, string version, DateTimeOffset since) => Query(
        "SELECT blocked FROM site_verdicts WHERE host = $h AND version = $v AND checked > $since",
        r => (long)r["blocked"] != 0, ("$h", host), ("$v", version), ("$since", Ts(since))) is [var blocked, ..] ? blocked : null;

    public void PutSiteVerdict(string host, string version, bool blocked, DateTimeOffset checkedAt) => Exec("""
        INSERT INTO site_verdicts (host, version, blocked, checked) VALUES ($h, $v, $b, $c)
        ON CONFLICT(host, version) DO UPDATE SET blocked = excluded.blocked, checked = excluded.checked
        """, ("$h", host), ("$v", version), ("$b", blocked ? 1 : 0), ("$c", Ts(checkedAt)));

    /// <summary>Forgets answers of other filter versions, and answers checked before <paramref name="before"/>.</summary>
    public int PruneSiteVerdicts(string? version, DateTimeOffset before) =>
        Exec("DELETE FROM site_verdicts WHERE (version <> $v AND version <> $ai) OR checked < $t", ("$v", version ?? ""), ("$ai", AiSiteChecker.Version), ("$t", Ts(before)));

    public int SiteVerdictCount() => Convert.ToInt32(Scalar("SELECT COUNT(*) FROM site_verdicts"));

    // ------------------------------------------------------------------ downtime

    public void AddGrant(DowntimeGrant g) => Exec("INSERT INTO downtime_grants (id, created, until, json) VALUES ($id, $c, $u, $j)",
        ("$id", g.Id), ("$c", Ts(g.Created)), ("$u", Ts(g.Until)), ("$j", KcJson.Serialize(g)));

    /// <summary>Password unlocks that have not ended at <paramref name="now"/>.</summary>
    public List<DowntimeGrant> Grants(DateTimeOffset now) => Query("SELECT json FROM downtime_grants WHERE until > $now ORDER BY until",
        r => KcJson.Deserialize<DowntimeGrant>((string)r["json"])!, ("$now", Ts(now)));

    public int PruneGrants(DateTimeOffset endedBefore) => Exec("DELETE FROM downtime_grants WHERE until < $t", ("$t", Ts(endedBefore)));

    // ------------------------------------------------------------------ time limits

    /// <summary>Each category once.</summary>
    public void AddLimitUsage(string day, string userSid, IEnumerable<string> categories, long ms)
    {
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            foreach (var category in categories.Distinct())
            {
                using var cmd = Cmd("""
                    INSERT INTO limit_usage (day, user_sid, category, used_ms) VALUES ($d, $u, $c, $ms)
                    ON CONFLICT(day, user_sid, category) DO UPDATE SET used_ms = used_ms + excluded.used_ms
                    """, [("$d", day), ("$u", userSid), ("$c", category), ("$ms", ms)]);
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>In milliseconds.</summary>
    public Dictionary<string, long> LimitUsage(string day, string userSid) =>
        Query("SELECT category, used_ms FROM limit_usage WHERE day = $d AND user_sid = $u", r => ((string)r["category"], (long)r["used_ms"]),
            ("$d", day), ("$u", userSid)).ToDictionary(x => x.Item1, x => x.Item2);

    /// <summary>They get a status line each.</summary>
    public List<string> LimitUsers(string day) =>
        Query("SELECT DISTINCT user_sid FROM limit_usage WHERE day = $d", r => (string)r["user_sid"], ("$d", day));

    public void AddLimitGrant(ExtraTime g, DateTimeOffset created) => Exec("""
        INSERT INTO limit_grants (id, day, user_sid, category, minutes, created) VALUES ($id, $d, $u, $c, $m, $t)
        """, ("$id", g.Id), ("$d", g.Day), ("$u", g.UserSid), ("$c", g.CategoryId), ("$m", g.Minutes), ("$t", Ts(created)));

    public List<ExtraTime> LimitGrants(string day, string userSid) =>
        Query("SELECT id, category, minutes FROM limit_grants WHERE day = $d AND user_sid = $u",
            r => new ExtraTime { Id = (string)r["id"], Day = day, UserSid = userSid, CategoryId = (string)r["category"], Minutes = (int)(long)r["minutes"] },
            ("$d", day), ("$u", userSid));

    public int PruneLimits(string beforeDay) =>
        Exec("DELETE FROM limit_usage WHERE day < $d", ("$d", beforeDay)) + Exec("DELETE FROM limit_grants WHERE day < $d", ("$d", beforeDay));

    // ------------------------------------------------------------------ YouTube approvals given on the PC

    public sealed record YouTubeGrant(string Key, string Scope, YouTubeAsk Ask, DateTimeOffset Created);

    public static string GrantKey(YouTubeAsk ask, string scope) =>
        scope == YouTubeAsk.ScopeChannel ? "channel:" + (ask.ChannelKey ?? "").ToLowerInvariant() : "video:" + ask.VideoId;

    public void AddYouTubeGrant(YouTubeAsk ask, string scope, DateTimeOffset now) => Exec("""
        INSERT INTO youtube_grants (key, scope, json, created) VALUES ($k, $s, $j, $c)
        ON CONFLICT(key) DO UPDATE SET json = excluded.json, created = excluded.created
        """, ("$k", GrantKey(ask, scope)), ("$s", scope), ("$j", KcJson.Serialize(ask)), ("$c", Ts(now)));

    public List<YouTubeGrant> YouTubeGrants() => Query("SELECT * FROM youtube_grants ORDER BY created",
        r => new YouTubeGrant((string)r["key"], (string)r["scope"], KcJson.Deserialize<YouTubeAsk>((string)r["json"]) ?? new(), ParseTs((string)r["created"])));

    public void RemoveYouTubeGrant(string key) => Exec("DELETE FROM youtube_grants WHERE key = $k", ("$k", key));

    /// <summary>To unmute them afterwards.</summary>
    public List<string> MutedAudio(uint sessionId) => Query("SELECT audio_session FROM downtime_muted WHERE session_id = $s ORDER BY audio_session",
        r => (string)r["audio_session"], ("$s", (long)sessionId));

    public void SetMutedAudio(uint sessionId, IEnumerable<string> audioSessions)
    {
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            using (var del = Cmd("DELETE FROM downtime_muted WHERE session_id = $s", [("$s", (long)sessionId)])) { del.Transaction = tx; del.ExecuteNonQuery(); }
            foreach (var a in audioSessions.Distinct())
            {
                using var ins = Cmd("INSERT INTO downtime_muted (session_id, audio_session) VALUES ($s, $a)", [("$s", (long)sessionId), ("$a", a)]);
                ins.Transaction = tx;
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // ------------------------------------------------------------------ integrity

    /// <summary>"ok" when SQLite finds nothing wrong.</summary>
    public string QuickCheck() => Scalar("PRAGMA quick_check") as string ?? "?";

    /// <summary>Consistent, while in use.</summary>
    public void BackupTo(string path)
    {
        lock (_lock)
        {
            using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            dest.Open();
            _c.BackupDatabase(dest);
        }
    }
}
