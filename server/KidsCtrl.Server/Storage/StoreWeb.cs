using KidsCtrl.Shared;
using Microsoft.Data.Sqlite;

namespace KidsCtrl.Server.Storage;

/// <summary>A site's activity summed over some days (one account, or every child).</summary>
/// <param name="Last">Null when only older agents reported it (see <paramref name="LastDay"/>).</param>
/// <param name="FirstDay">The first visit by the same accounts, in all the activity kept.</param>
public sealed record SiteTotal(string Host, long Pages, long Seconds, long Blocked, string LastDay, DateTimeOffset? Last, string FirstDay);

/// <summary>Summed over some days.</summary>
public sealed record VideoTotal(string Kind, string VideoId, string? Title, string? Channel, string? Artist, string? Album, long Seconds,
    string LastDay, DateTimeOffset? Last, int Days);

/// <summary>
/// A PC's Cloudflare Gateway objects: a DNS location (its own DoH address) and the DNS rule for that location.
/// <see cref="Traffic"/> is the rule's expression as last sent. <see cref="Version"/> changes with it and goes to the PC.
/// </summary>
public sealed class GatewayDeviceRow
{
    public string DeviceId { get; set; } = "";
    public string? LocationId { get; set; }
    public string? DohSubdomain { get; set; }
    public string? RuleId { get; set; }
    public string? Traffic { get; set; }
    public string? Version { get; set; }
    public DateTimeOffset? Since { get; set; }
    public bool BlockAll { get; set; }
    public DateTimeOffset? Synced { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset? ErrorAt { get; set; }

    public string? DohUrl => DohSubdomain is { Length: > 0 } sub ? $"https://{sub}.cloudflare-gateway.com/dns-query" : null;

    /// <summary>Set once the rule is in place at Cloudflare.</summary>
    public CategoryFilter? Filter => DohUrl is { } url && RuleId != null && Version != null && Since is { } since
        ? new CategoryFilter { DohUrl = url, Version = Version, Since = since, BlockAll = BlockAll }
        : null;
}

/// <summary>
/// What KidsCtrl knows about one website, kept long term so that it is looked up once. <see cref="Categories"/> null =
/// not known yet, empty = Cloudflare has no category.
/// </summary>
public sealed class SiteInfoRow
{
    public string Host { get; set; } = "";
    public List<int>? Categories { get; set; }
    public string? CategoriesSource { get; set; }
    public DateTimeOffset? CategoriesAt { get; set; }
    public string? Description { get; set; }
    public string? DescriptionSource { get; set; }
    public DateTimeOffset? DescriptionAt { get; set; }
    public DateTimeOffset FirstSeen { get; set; }
    /// <summary>When KidsCtrl last asked Gateway about it. Its categories then show up in Gateway's log.</summary>
    public DateTimeOffset? ProbedAt { get; set; }
    public int Tries { get; set; }
    public string? Error { get; set; }
}

public sealed partial class Store
{
    // ------------------------------------------------------------------ what KidsCtrl knows about websites (site_info)

    static SiteInfoRow MapSiteInfo(SqliteDataReader r) => new()
    {
        Host = (string)r["host"],
        Categories = Str(r, "categories_json") is { } json ? KcJson.Deserialize<List<int>>(json) : null,
        CategoriesSource = Str(r, "categories_source"), CategoriesAt = Str(r, "categories_at") is { } c ? ParseTs(c) : null,
        Description = Str(r, "description"), DescriptionSource = Str(r, "description_source"),
        DescriptionAt = Str(r, "description_at") is { } d ? ParseTs(d) : null,
        FirstSeen = ParseTs((string)r["first_seen"]), ProbedAt = Str(r, "probed_at") is { } p ? ParseTs(p) : null,
        Tries = (int)(long)r["tries"], Error = Str(r, "error"),
    };

    /// <summary>A website that a block page asked about before the activity brings it.</summary>
    public void AddSite(string host, DateTimeOffset now, Tx? tx = null) => With(tx, t =>
        t.Exec("INSERT OR IGNORE INTO site_info (host, first_seen) VALUES ($h, $now)", ("$h", host), ("$now", Ts(now))));

    /// <summary>Every website in the web activity, so that each gets a site_info row.</summary>
    public int AddActivitySites(DateTimeOffset now, Tx? tx = null) => With(tx, t => t.Exec("""
        INSERT OR IGNORE INTO site_info (host, first_seen) SELECT DISTINCT host, $now FROM web_sites
        """, ("$now", Ts(now))));

    /// <summary>
    /// Sites with unknown or stale categories, except those that failed recently. Oldest first.
    /// </summary>
    public List<SiteInfoRow> SitesNeedingCategories(DateTimeOffset staleBefore, DateTimeOffset retryFailedAfter, int max, Tx? tx = null) => With(tx, t => t.Query("""
        SELECT * FROM site_info
        WHERE (categories_at IS NULL OR categories_at < $stale) AND (error IS NULL OR probed_at IS NULL OR probed_at < $retry)
        ORDER BY first_seen LIMIT $n
        """, MapSiteInfo, ("$stale", Ts(staleBefore)), ("$retry", Ts(retryFailedAfter)), ("$n", max)));

    public void SiteProbed(string host, DateTimeOffset now, Tx? tx = null) => With(tx, t =>
        t.Exec("UPDATE site_info SET probed_at = $now, tries = tries + 1 WHERE host = $h", ("$h", host), ("$now", Ts(now))));

    public void SetSiteCategories(string host, IEnumerable<int> categories, string source, DateTimeOffset now, Tx? tx = null) => With(tx, t => t.Exec("""
        UPDATE site_info SET categories_json = $c, categories_source = $s, categories_at = $now, tries = 0, error = NULL WHERE host = $h
        """, ("$h", host), ("$c", KcJson.Serialize(categories.Distinct().Order().ToList())), ("$s", source), ("$now", Ts(now))));

    public void SetSiteError(string host, string error, Tx? tx = null) => With(tx, t =>
        t.Exec("UPDATE site_info SET error = $e, tries = 0 WHERE host = $h", ("$h", host), ("$e", error)));

    public Dictionary<string, SiteInfoRow> SiteInfo(IEnumerable<string> hosts, Tx? tx = null) => With(tx, t =>
    {
        var result = new Dictionary<string, SiteInfoRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in hosts.Distinct().Chunk(400))
        {
            var names = chunk.Select((h, i) => ("$h" + i, (object?)h)).ToArray();
            foreach (var row in t.Query($"SELECT * FROM site_info WHERE host IN ({string.Join(",", names.Select(n => n.Item1))})", MapSiteInfo, names))
                result[row.Host] = row;
        }
        return result;
    });

    public (int Known, int Waiting) SiteInfoCounts(Tx? tx = null) => With(tx, t => t.Query("""
        SELECT COALESCE(SUM(categories_at IS NOT NULL), 0) AS known, COALESCE(SUM(categories_at IS NULL), 0) AS waiting FROM site_info
        """, r => ((int)(long)r["known"], (int)(long)r["waiting"]))[0]);

    // ------------------------------------------------------------------ web activity

    /// <summary>
    /// Each site's totals over the PC's days for one account, or every account when <paramref name="userSid"/> is null.
    /// Most time first. Each has the first visit day by the same accounts, from before those days too.
    /// </summary>
    public List<SiteTotal> WebSites(string deviceId, string? userSid, string fromDay, string toDay, Tx? tx = null) => With(tx, t => t.Query("""
        WITH firsts AS (SELECT host, MIN(day) AS first_day FROM web_sites WHERE device_id = $d AND ($u IS NULL OR user_sid = $u) GROUP BY host)
        SELECT w.host, SUM(pages) AS pages, SUM(seconds) AS seconds, SUM(blocked) AS blocked, MAX(day) AS last_day, MAX(last) AS last,
               f.first_day
        FROM web_sites w JOIN firsts f ON f.host = w.host
        WHERE device_id = $d AND ($u IS NULL OR user_sid = $u) AND day >= $from AND day <= $to
        GROUP BY w.host ORDER BY seconds DESC, pages DESC, w.host
        """, r => new SiteTotal((string)r["host"], (long)r["pages"], (long)r["seconds"], (long)r["blocked"], (string)r["last_day"], ParseTsOrNull(r, "last"),
            (string)r["first_day"]),
        ("$d", deviceId), ("$u", userSid), ("$from", fromDay), ("$to", toDay)));

    /// <summary>Newest first, at most <paramref name="limit"/>.</summary>
    public List<SearchRow> WebSearches(string deviceId, string? userSid, string fromDay, string toDay, int limit, Tx? tx = null) => With(tx, t => t.Query("""
        SELECT * FROM web_searches WHERE device_id = $d AND ($u IS NULL OR user_sid = $u) AND day >= $from AND day <= $to
        ORDER BY time DESC LIMIT $n
        """, r => new SearchRow
        {
            Id = (string)r["id"], Time = ParseTs((string)r["time"]), Day = (string)r["day"], UserSid = (string)r["user_sid"],
            UserName = Str(r, "user_name"), Engine = (string)r["engine"], Query = (string)r["query"],
        }, ("$d", deviceId), ("$u", userSid), ("$from", fromDay), ("$to", toDay), ("$n", limit)));

    /// <summary>
    /// Most time first, at most <paramref name="limit"/> of each kind. The title and names are from the latest day that has them.
    /// </summary>
    public List<VideoTotal> WebVideos(string deviceId, string? userSid, string fromDay, string toDay, int limit, Tx? tx = null) => With(tx, t => t.Query("""
        WITH totals AS (
            SELECT kind, video_id, SUM(seconds) AS seconds, MAX(day) AS last_day, MAX(last) AS last, COUNT(DISTINCT day) AS days,
                   ROW_NUMBER() OVER (PARTITION BY kind ORDER BY SUM(seconds) DESC, MAX(last) DESC) AS n
            FROM web_videos WHERE device_id = $d AND ($u IS NULL OR user_sid = $u) AND day >= $from AND day <= $to
            GROUP BY kind, video_id)
        SELECT t.*,
            (SELECT title FROM web_videos v WHERE v.device_id = $d AND v.kind = t.kind AND v.video_id = t.video_id AND title IS NOT NULL ORDER BY day DESC LIMIT 1) AS title,
            (SELECT channel FROM web_videos v WHERE v.device_id = $d AND v.kind = t.kind AND v.video_id = t.video_id AND channel IS NOT NULL ORDER BY day DESC LIMIT 1) AS channel,
            (SELECT artist FROM web_videos v WHERE v.device_id = $d AND v.kind = t.kind AND v.video_id = t.video_id AND artist IS NOT NULL ORDER BY day DESC LIMIT 1) AS artist,
            (SELECT album FROM web_videos v WHERE v.device_id = $d AND v.kind = t.kind AND v.video_id = t.video_id AND album IS NOT NULL ORDER BY day DESC LIMIT 1) AS album
        FROM totals t WHERE n <= $n ORDER BY kind, seconds DESC, last DESC
        """, r => new VideoTotal((string)r["kind"], (string)r["video_id"], Str(r, "title"), Str(r, "channel"), Str(r, "artist"), Str(r, "album"),
            (long)r["seconds"], (string)r["last_day"], ParseTsOrNull(r, "last"), (int)(long)r["days"]),
        ("$d", deviceId), ("$u", userSid), ("$from", fromDay), ("$to", toDay), ("$n", limit)));

    /// <summary>With their last known name.</summary>
    public List<(string UserSid, string? UserName)> WebAccounts(string deviceId, string sinceDay, Tx? tx = null) => With(tx, t => t.Query("""
        SELECT user_sid, MAX(user_name) AS user_name FROM (
            SELECT user_sid, user_name FROM web_sites WHERE device_id = $d AND day >= $since
            UNION ALL SELECT user_sid, user_name FROM web_searches WHERE device_id = $d AND day >= $since
            UNION ALL SELECT user_sid, user_name FROM web_videos WHERE device_id = $d AND day >= $since)
        GROUP BY user_sid
        """, r => ((string)r["user_sid"], Str(r, "user_name")), ("$d", deviceId), ("$since", sinceDay)));

    public DateTimeOffset? WebUpdated(string deviceId, Tx? tx = null) => With(tx, t =>
        t.Scalar("SELECT MAX(u) FROM (SELECT MAX(updated) AS u FROM web_sites WHERE device_id = $d UNION ALL SELECT MAX(updated) FROM web_videos WHERE device_id = $d)",
            ("$d", deviceId)) is string s ? ParseTs(s) : (DateTimeOffset?)null);

    // ------------------------------------------------------------------ Cloudflare Gateway objects (GatewaySync)

    static GatewayDeviceRow MapGateway(SqliteDataReader r) => new()
    {
        DeviceId = (string)r["device_id"], LocationId = Str(r, "location_id"), DohSubdomain = Str(r, "doh_subdomain"), RuleId = Str(r, "rule_id"),
        Traffic = Str(r, "traffic"), Version = Str(r, "version"), Since = Str(r, "since") is { } since ? ParseTs(since) : null,
        BlockAll = (long)r["block_all"] != 0, Synced = Str(r, "synced") is { } synced ? ParseTs(synced) : null,
        Error = Str(r, "error"), ErrorAt = Str(r, "error_at") is { } at ? ParseTs(at) : null,
    };

    public GatewayDeviceRow? GetGatewayDevice(string deviceId, Tx? tx = null) => With(tx, t =>
        t.Query("SELECT * FROM gateway_devices WHERE device_id = $d", MapGateway, ("$d", deviceId)).FirstOrDefault());

    public List<GatewayDeviceRow> ListGatewayDevices(Tx? tx = null) => With(tx, t => t.Query("SELECT * FROM gateway_devices", MapGateway));

    public void SaveGatewayDevice(GatewayDeviceRow g, Tx? tx = null) => With(tx, t => t.Exec("""
        INSERT INTO gateway_devices (device_id, location_id, doh_subdomain, rule_id, traffic, version, since, block_all, synced, error, error_at)
        VALUES ($d, $loc, $doh, $rule, $traffic, $v, $since, $all, $synced, $err, $errAt)
        ON CONFLICT(device_id) DO UPDATE SET location_id = excluded.location_id, doh_subdomain = excluded.doh_subdomain, rule_id = excluded.rule_id,
            traffic = excluded.traffic, version = excluded.version, since = excluded.since, block_all = excluded.block_all,
            synced = excluded.synced, error = excluded.error, error_at = excluded.error_at
        """, ("$d", g.DeviceId), ("$loc", g.LocationId), ("$doh", g.DohSubdomain), ("$rule", g.RuleId), ("$traffic", g.Traffic),
        ("$v", g.Version), ("$since", g.Since is { } s ? Ts(s) : null), ("$all", g.BlockAll ? 1 : 0),
        ("$synced", g.Synced is { } y ? Ts(y) : null), ("$err", g.Error), ("$errAt", g.ErrorAt is { } e ? Ts(e) : null)));

    public bool DeleteGatewayDevice(string deviceId, Tx? tx = null) => With(tx, t => t.Exec("DELETE FROM gateway_devices WHERE device_id = $d", ("$d", deviceId)) > 0);
}
