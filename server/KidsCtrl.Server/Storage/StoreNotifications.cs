using KidsCtrl.Shared;
using Microsoft.Data.Sqlite;

namespace KidsCtrl.Server.Storage;

/// <summary>Something that happened on a PC, often waiting for the parents' answer.</summary>
public sealed class NotificationRow
{
    public string Id { get; set; } = "";
    public string? DeviceId { get; set; }
    public string Kind { get; set; } = "";
    public DateTimeOffset Created { get; set; }
    /// <summary>Changes with more news (more new programs, another alert). Also its place in the list.</summary>
    public DateTimeOffset Updated { get; set; }
    public string Title { get; set; } = "";
    public string? Body { get; set; }
    /// <summary>For a child's request: its server ID.</summary>
    public string? RequestId { get; set; }
    /// <summary>Waits for the parent to answer, review or fix something until resolved.</summary>
    public bool ActionRequired { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    /// <summary>approved, denied, reviewed, fixed...</summary>
    public string? Resolution { get; set; }
    public string? Key { get; set; }
    /// <summary>Kind-specific facts as JSON, for example the new programs' paths.</summary>
    public string? DataJson { get; set; }
    // For the parent who asks:
    public DateTimeOffset? DeliveredAt { get; set; }
    public string? DeliveredVia { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
    public string? ReadVia { get; set; }

    public bool Open => ActionRequired && ResolvedAt is null;
}

public static class NotificationKinds
{
    /// <summary>A program, using the PC during downtime, or a YouTube video.</summary>
    public const string Request = "request";
    /// <summary>Programs installed since the first scan, waiting for review.</summary>
    public const string NewPrograms = "newPrograms";
    /// <summary>Tamper, uninstall, a program that could not be closed, a failing downtime screen, a closed tray.</summary>
    public const string Alert = "alert";
    /// <summary>A PC's Windows is not on the family's time zone.</summary>
    public const string TimeZone = "timeZone";
    /// <summary>News that needs no action, for example a video allowed on the PC with the password.</summary>
    public const string Info = "info";
    /// <summary>A program allowed on the PC with the unlock password: make a rule for it?</summary>
    public const string TemporaryAllow = "temporaryAllow";
    /// <summary>"Send a test notification" in Settings.</summary>
    public const string Test = "test";
}

/// <summary>A browser that a parent turned notifications on in (Web Push).</summary>
public sealed class PushSubscriptionRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string Endpoint { get; set; } = "";
    public string P256dh { get; set; } = "";
    public string Auth { get; set; } = "";
    public string? UserAgent { get; set; }
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset? LastSent { get; set; }
    public string? LastError { get; set; }
    public int Failures { get; set; }
}

public sealed partial class Store
{
    // ------------------------------------------------------------------ notifications

    static NotificationRow MapNotification(SqliteDataReader r) => new()
    {
        Id = (string)r["id"], DeviceId = Str(r, "device_id"), Kind = (string)r["kind"], Created = ParseTs((string)r["created"]),
        Updated = ParseTs((string)r["updated"]), Title = (string)r["title"], Body = Str(r, "body"), RequestId = Str(r, "request_id"),
        ActionRequired = (long)r["action_required"] != 0, ResolvedAt = ParseTsOrNull(r, "resolved_at"), Resolution = Str(r, "resolution"),
        Key = Str(r, "key"), DataJson = Str(r, "data_json"),
        DeliveredAt = Has(r, "delivered_at") ? ParseTsOrNull(r, "delivered_at") : null, DeliveredVia = Has(r, "delivered_via") ? Str(r, "delivered_via") : null,
        ReadAt = Has(r, "read_at") ? ParseTsOrNull(r, "read_at") : null, ReadVia = Has(r, "read_via") ? Str(r, "read_via") : null,
    };

    static bool Has(SqliteDataReader r, string col)
    {
        for (int i = 0; i < r.FieldCount; i++) if (r.GetName(i) == col) return true;
        return false;
    }

    const string NotificationSelect = """
        SELECT n.*, s.delivered_at, s.delivered_via, s.read_at, s.read_via FROM notifications n
        LEFT JOIN notification_status s ON s.notification_id = n.id AND s.user_id = $user
        """;

    public void AddNotification(NotificationRow n, Tx? tx = null) => With(tx, t => t.Exec("""
        INSERT INTO notifications (id, device_id, kind, created, updated, title, body, request_id, action_required, resolved_at, resolution, key, data_json)
        VALUES ($id, $d, $k, $c, $u, $t, $b, $r, $a, $ra, $res, $key, $data)
        """, ("$id", n.Id), ("$d", n.DeviceId), ("$k", n.Kind), ("$c", Ts(n.Created)), ("$u", Ts(n.Updated)), ("$t", n.Title), ("$b", n.Body),
        ("$r", n.RequestId), ("$a", n.ActionRequired ? 1 : 0), ("$ra", n.ResolvedAt is { } ra ? Ts(ra) : null), ("$res", n.Resolution),
        ("$key", n.Key), ("$data", n.DataJson)));

    /// <summary>New text for an open notification: it moves to the top and is unread again for every parent.</summary>
    public void RefreshNotification(NotificationRow n, Tx? tx = null) => With(tx, t =>
    {
        t.Exec("UPDATE notifications SET title = $t, body = $b, updated = $u, data_json = $data WHERE id = $id",
            ("$id", n.Id), ("$t", n.Title), ("$b", n.Body), ("$u", Ts(n.Updated)), ("$data", n.DataJson));
        t.Exec("UPDATE notification_status SET read_at = NULL, read_via = NULL, delivered_at = NULL, delivered_via = NULL WHERE notification_id = $id", ("$id", n.Id));
    });

    public NotificationRow? GetNotification(string id, long userId, Tx? tx = null) =>
        With(tx, t => t.Query(NotificationSelect + " WHERE n.id = $id", MapNotification, ("$id", id), ("$user", userId)).FirstOrDefault());

    /// <summary>One per key.</summary>
    public NotificationRow? OpenNotification(string key, Tx? tx = null) =>
        With(tx, t => t.Query(NotificationSelect + " WHERE n.key = $key AND n.resolved_at IS NULL ORDER BY n.updated DESC LIMIT 1",
            MapNotification, ("$key", key), ("$user", 0L)).FirstOrDefault());

    public List<NotificationRow> NotificationsForRequest(string requestId, Tx? tx = null) =>
        With(tx, t => t.Query(NotificationSelect + " WHERE n.request_id = $r", MapNotification, ("$r", requestId), ("$user", 0L)));

    /// <param name="filter">all, open (waiting for an answer) or unread (for <paramref name="userId"/>).</param>
    /// <param name="before">Paging: only ones updated before this.</param>
    public List<NotificationRow> ListNotifications(long userId, string? deviceId, string filter, DateTimeOffset? before, int limit, Tx? tx = null) =>
        With(tx, t => t.Query(NotificationSelect + """
             WHERE ($d IS NULL OR n.device_id = $d) AND ($before IS NULL OR n.updated < $before)
             AND ($f = 'all' OR $f = 'open' AND n.action_required = 1 AND n.resolved_at IS NULL OR $f = 'unread' AND s.read_at IS NULL
                  OR $f = 'questions' AND n.kind = 'request')
             ORDER BY (n.action_required = 1 AND n.resolved_at IS NULL) DESC, n.updated DESC LIMIT $n
            """, MapNotification, ("$user", userId), ("$d", deviceId), ("$before", before is { } b ? Ts(b) : null), ("$f", filter), ("$n", limit)));

    public (int Unread, int Open) CountNotifications(long userId, Tx? tx = null) => With(tx, t =>
    {
        var unread = Convert.ToInt32(t.Scalar("""
            SELECT COUNT(*) FROM notifications n LEFT JOIN notification_status s ON s.notification_id = n.id AND s.user_id = $user
            WHERE s.read_at IS NULL
            """, ("$user", userId)));
        var open = Convert.ToInt32(t.Scalar("SELECT COUNT(*) FROM notifications WHERE action_required = 1 AND resolved_at IS NULL"));
        return (unread, open);
    });

    /// <summary>Only the first read counts: when, and through which channel.</summary>
    public int MarkNotificationsRead(long userId, IEnumerable<string> ids, string via, DateTimeOffset now, Tx? tx = null) => With(tx, t =>
        ids.Distinct().Sum(id => t.Exec("""
            INSERT INTO notification_status (notification_id, user_id, read_at, read_via) SELECT $id, $user, $now, $via WHERE EXISTS (SELECT 1 FROM notifications WHERE id = $id)
            ON CONFLICT(notification_id, user_id) DO UPDATE SET read_at = COALESCE(read_at, excluded.read_at), read_via = COALESCE(read_via, excluded.read_via)
            """, ("$id", id), ("$user", userId), ("$now", Ts(now)), ("$via", via))));

    public int MarkAllNotificationsRead(long userId, string? deviceId, string via, DateTimeOffset now, Tx? tx = null) => With(tx, t => t.Exec("""
        INSERT INTO notification_status (notification_id, user_id, read_at, read_via)
        SELECT id, $user, $now, $via FROM notifications WHERE ($d IS NULL OR device_id = $d)
        ON CONFLICT(notification_id, user_id) DO UPDATE SET read_at = COALESCE(read_at, excluded.read_at), read_via = COALESCE(read_via, excluded.read_via)
        """, ("$user", userId), ("$d", deviceId), ("$now", Ts(now)), ("$via", via)));

    /// <summary>The service worker reports it.</summary>
    public bool MarkNotificationDelivered(long userId, string id, string via, DateTimeOffset now, Tx? tx = null) => With(tx, t => t.Exec("""
        INSERT INTO notification_status (notification_id, user_id, delivered_at, delivered_via) SELECT $id, $user, $now, $via WHERE EXISTS (SELECT 1 FROM notifications WHERE id = $id)
        ON CONFLICT(notification_id, user_id) DO UPDATE SET delivered_at = COALESCE(delivered_at, excluded.delivered_at), delivered_via = COALESCE(delivered_via, excluded.delivered_via)
        """, ("$id", id), ("$user", userId), ("$now", Ts(now)), ("$via", via)) > 0);

    public int ResolveNotifications(string? requestId, string? key, string resolution, DateTimeOffset now, Tx? tx = null) => With(tx, t => t.Exec("""
        UPDATE notifications SET resolved_at = $now, resolution = $res, updated = $now
        WHERE resolved_at IS NULL AND action_required = 1 AND ($r IS NOT NULL AND request_id = $r OR $k IS NOT NULL AND key = $k)
        """, ("$r", requestId), ("$k", key), ("$res", resolution), ("$now", Ts(now))));

    /// <summary>Kept as long as activity (<see cref="Maintenance.EventRetention"/>). Open ones stay.</summary>
    public int PruneNotifications(DateTimeOffset olderThan, Tx? tx = null) =>
        With(tx, t => t.Exec("DELETE FROM notifications WHERE updated < $t AND NOT (action_required = 1 AND resolved_at IS NULL)", ("$t", Ts(olderThan))));

    // ------------------------------------------------------------------ browser notifications (Web Push)

    public void SetNotifyBrowser(long userId, bool on, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE users SET notify_browser = $on WHERE id = $id", ("$id", userId), ("$on", on ? 1 : 0)));

    static PushSubscriptionRow MapPush(SqliteDataReader r) => new()
    {
        Id = (long)r["id"], UserId = (long)r["user_id"], Endpoint = (string)r["endpoint"], P256dh = (string)r["p256dh"], Auth = (string)r["auth"],
        UserAgent = Str(r, "user_agent"), Created = ParseTs((string)r["created"]), LastSent = ParseTsOrNull(r, "last_sent"),
        LastError = Str(r, "last_error"), Failures = (int)(long)r["failures"],
    };

    /// <summary>Adds the subscription, or moves it to this parent with new keys.</summary>
    public void SavePushSubscription(long userId, string endpoint, string p256dh, string auth, string? userAgent, DateTimeOffset now, Tx? tx = null) =>
        With(tx, t => t.Exec("""
            INSERT INTO push_subscriptions (user_id, endpoint, p256dh, auth, user_agent, created) VALUES ($u, $e, $p, $a, $ua, $now)
            ON CONFLICT(endpoint) DO UPDATE SET user_id = excluded.user_id, p256dh = excluded.p256dh, auth = excluded.auth,
                user_agent = excluded.user_agent, failures = 0, last_error = NULL
            """, ("$u", userId), ("$e", endpoint), ("$p", p256dh), ("$a", auth), ("$ua", userAgent), ("$now", Ts(now))));

    public List<PushSubscriptionRow> PushSubscriptions(long? userId = null, Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM push_subscriptions WHERE $u IS NULL OR user_id = $u ORDER BY id", MapPush, ("$u", userId)));

    public bool DeletePushSubscription(long? userId, long? id, string? endpoint, Tx? tx = null) => With(tx, t => t.Exec(
        "DELETE FROM push_subscriptions WHERE ($u IS NULL OR user_id = $u) AND ($id IS NULL OR id = $id) AND ($e IS NULL OR endpoint = $e)",
        ("$u", userId), ("$id", id), ("$e", endpoint)) > 0);

    public void PushResult(long id, string? error, DateTimeOffset now, Tx? tx = null) => With(tx, t => error is null
        ? t.Exec("UPDATE push_subscriptions SET last_sent = $now, last_error = NULL, failures = 0 WHERE id = $id", ("$id", id), ("$now", Ts(now)))
        : t.Exec("UPDATE push_subscriptions SET last_error = $e, failures = failures + 1 WHERE id = $id", ("$id", id), ("$e", error)));
}
