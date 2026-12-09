using Microsoft.Data.Sqlite;

namespace KidsCtrl.Server.Storage;

/// <summary>
/// By the app's key in any account's profile. At null: not categorized yet. <see cref="Due"/>: a new install waits until
/// then. <see cref="Error"/>: why the last try failed.
/// </summary>
public sealed record AppInfoRow(string Key, int? Category, double? Confidence, string? Description, string? Website, string? Model,
    DateTimeOffset? At, DateTimeOffset? Due, DateTimeOffset? TriedAt, string? Error);

public sealed partial class Store
{
    // ------------------------------------------------------------------ what the AI said about each app (app_info)

    static AppInfoRow MapAppInfo(SqliteDataReader r) => new((string)r["key"], r["category"] is long c ? (int)c : null,
        r["confidence"] as double?, Str(r, "description"), Str(r, "website"), Str(r, "model"),
        ParseTsOrNull(r, "at"), ParseTsOrNull(r, "due"), ParseTsOrNull(r, "tried_at"), Str(r, "error"));

    public Dictionary<string, AppInfoRow> AllAppInfo(Tx? tx = null) =>
        With(tx, t => t.Query("SELECT * FROM app_info", MapAppInfo).ToDictionary(a => a.Key, StringComparer.Ordinal));

    public int CountCategorizedApps(Tx? tx = null) => With(tx, t => Convert.ToInt32(t.Scalar("SELECT COUNT(*) FROM app_info WHERE at IS NOT NULL")));

    /// <summary>Categorized at <paramref name="due"/>, or later when more files keep arriving.</summary>
    public void SetAppDue(string key, DateTimeOffset due, Tx? tx = null) => With(tx, t => t.Exec("""
        INSERT INTO app_info (key, due) VALUES ($k, $due)
        ON CONFLICT(key) DO UPDATE SET due = MAX(COALESCE(due, ''), excluded.due) WHERE at IS NULL
        """, ("$k", key), ("$due", Ts(due))));

    /// <summary>Oldest first.</summary>
    public List<string> DueApps(DateTimeOffset now, Tx? tx = null) => With(tx, t =>
        t.Query("SELECT key FROM app_info WHERE at IS NULL AND due <= $now ORDER BY due", r => (string)r["key"], ("$now", Ts(now))));

    public void SetAppInfo(string key, int category, double? confidence, string? description, string? website, string model, DateTimeOffset now, Tx? tx = null) =>
        With(tx, t => t.Exec("""
            INSERT INTO app_info (key, category, confidence, description, website, model, at) VALUES ($k, $c, $conf, $d, $w, $m, $now)
            ON CONFLICT(key) DO UPDATE SET category = $c, confidence = $conf, description = $d, website = $w, model = $m, at = $now,
                due = NULL, tried_at = NULL, error = NULL
            """, ("$k", key), ("$c", category), ("$conf", confidence), ("$d", description), ("$w", website), ("$m", model), ("$now", Ts(now))));

    /// <summary>The app goes back to the backlog. A new install no longer waits.</summary>
    public void SetAppError(string key, string error, DateTimeOffset now, Tx? tx = null) => With(tx, t => t.Exec("""
        INSERT INTO app_info (key, tried_at, error) VALUES ($k, $now, $e)
        ON CONFLICT(key) DO UPDATE SET tried_at = $now, error = $e, due = NULL
        """, ("$k", key), ("$now", Ts(now)), ("$e", error)));

    /// <summary>A new install that is no longer listed no longer waits.</summary>
    public void ClearAppDue(string key, Tx? tx = null) => With(tx, t => t.Exec("UPDATE app_info SET due = NULL WHERE key = $k", ("$k", key)));
}
