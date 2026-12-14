using Microsoft.Data.Sqlite;

namespace KidsCtrl.Server.Storage;

/// <summary>The server's SQLite database (server.db in the data folder): connections and schema migrations.</summary>
public sealed class Database
{
    readonly string _connectionString;

    public string FilePath { get; }

    public Database(string path)
    {
        FilePath = path;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        Exec(c, "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 10000;");
        return c;
    }

    /// <summary>Brings the schema up to date. Each migration runs once, in order, inside a transaction.</summary>
    public void Migrate()
    {
        // Create the file owner-only. SQLite gives its -wal and -shm files the same permissions.
        if (!File.Exists(FilePath) && !OperatingSystem.IsWindows())
            File.Create(FilePath, 0, FileOptions.None).Dispose();
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var c = Open();
        Exec(c, "PRAGMA journal_mode = WAL;");
        Exec(c, "CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL)");
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version";
        var current = Convert.ToInt32(cmd.ExecuteScalar());
        if (current > Migrations.Length)
            throw new InvalidOperationException($"server.db has schema version {current}, but this server only knows {Migrations.Length}. Use a newer kidsctrl-server.");
        for (int i = current; i < Migrations.Length; i++)
        {
            using var tx = c.BeginTransaction();
            Exec(c, Migrations[i], tx);
            Exec(c, $"INSERT INTO schema_version (version) VALUES ({i + 1})", tx);
            tx.Commit();
        }
    }

    static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Never edit one that has shipped. Add a new one instead.</summary>
    static readonly string[] Migrations =
    [
        """
        CREATE TABLE settings (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        -- One-time codes the parent's page shows for pairing a PC. The code itself is kept (not a hash) because the
        -- server must compute pairing proofs with it; it is deleted once used and ignored once expired.
        CREATE TABLE pairing_codes (
            id      INTEGER PRIMARY KEY AUTOINCREMENT,
            code    TEXT NOT NULL,
            created TEXT NOT NULL,
            expires TEXT NOT NULL
        );

        CREATE TABLE devices (
            id               TEXT PRIMARY KEY,
            name             TEXT NOT NULL,
            token_hash       TEXT NOT NULL UNIQUE,
            created          TEXT NOT NULL,
            last_seen        TEXT,
            agent_version    TEXT,
            os_json          TEXT,
            status_json      TEXT,
            browsers_json    TEXT,
            applied_revision INTEGER NOT NULL DEFAULT 0,
            last_scan        TEXT,
            alerts_seen      TEXT,
            -- What the parent chose for this PC.
            mode             TEXT NOT NULL DEFAULT 'audit',
            default_action   TEXT NOT NULL DEFAULT 'block',
            web_json         TEXT NOT NULL,
            youtube_json     TEXT NOT NULL,
            initial_policy   INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE device_users (
            device_id       TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            sid             TEXT NOT NULL,
            name            TEXT NOT NULL,
            is_admin        INTEGER NOT NULL,
            disabled        INTEGER NOT NULL DEFAULT 0,
            is_child        INTEGER NOT NULL,
            child_by_parent INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (device_id, sid)
        );

        CREATE TABLE inventory (
            device_id  TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            path       TEXT NOT NULL COLLATE NOCASE,
            item_json  TEXT NOT NULL,
            first_seen TEXT NOT NULL,
            last_seen  TEXT NOT NULL,
            is_new     INTEGER NOT NULL DEFAULT 0,
            removed    INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (device_id, path)
        );

        CREATE TABLE rules (
            id          TEXT PRIMARY KEY,
            device_id   TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            position    INTEGER NOT NULL,
            action      TEXT NOT NULL,
            type        TEXT NOT NULL,
            value       TEXT NOT NULL,
            description TEXT,
            source      TEXT NOT NULL,
            created     TEXT NOT NULL,
            updated     TEXT NOT NULL
        );
        CREATE INDEX rules_by_device ON rules (device_id, position);

        -- Every policy ever sent, exactly as signed.
        CREATE TABLE policy_revisions (
            device_id     TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            revision      INTEGER NOT NULL,
            created       TEXT NOT NULL,
            reason        TEXT NOT NULL,
            envelope_json TEXT NOT NULL,
            PRIMARY KEY (device_id, revision)
        );

        CREATE TABLE requests (
            id              TEXT PRIMARY KEY,
            device_id       TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            agent_id        TEXT NOT NULL,
            created         TEXT NOT NULL,
            request_json    TEXT NOT NULL,
            status          TEXT NOT NULL DEFAULT 'pending',
            decided_at      TEXT,
            decision_json   TEXT,
            policy_revision INTEGER,
            message         TEXT,
            UNIQUE (device_id, agent_id)
        );
        CREATE INDEX requests_by_status ON requests (status, created);

        CREATE TABLE events (
            device_id  TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            id         TEXT NOT NULL,
            time       TEXT NOT NULL,
            received   TEXT NOT NULL,
            type       TEXT NOT NULL,
            event_json TEXT NOT NULL,
            PRIMARY KEY (device_id, id)
        );
        CREATE INDEX events_by_time ON events (device_id, time);
        """,
        // The parent's built-in utility switches, only where they differ from the default. NULL = all defaults.
        """
        ALTER TABLE devices ADD COLUMN utilities_json TEXT;
        """,
        // Screen time and program time per hour of the PC's local time (day = yyyy-MM-dd), in seconds. Each hour's total
        // from the agent replaces the stored one.
        """
        CREATE TABLE usage_screen (
            device_id    TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            user_sid     TEXT NOT NULL COLLATE NOCASE,
            day          TEXT NOT NULL,
            hour         INTEGER NOT NULL,
            user_name    TEXT,
            active_s     INTEGER NOT NULL,
            untracked_s  INTEGER NOT NULL,
            updated      TEXT NOT NULL,
            PRIMARY KEY (device_id, user_sid, day, hour)
        );
        CREATE TABLE usage_programs (
            device_id    TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            user_sid     TEXT NOT NULL COLLATE NOCASE,
            day          TEXT NOT NULL,
            hour         INTEGER NOT NULL,
            path         TEXT NOT NULL COLLATE NOCASE,
            title        TEXT,
            used_s       INTEGER NOT NULL,
            open_s       INTEGER NOT NULL,
            updated      TEXT NOT NULL,
            PRIMARY KEY (device_id, user_sid, day, hour, path)
        );
        CREATE INDEX usage_screen_by_day ON usage_screen (day);
        CREATE INDEX usage_programs_by_day ON usage_programs (day);
        """,
        // Downtime: the parent's schedule (NULL = never set up), and the parent's unlock or lock.
        """
        ALTER TABLE devices ADD COLUMN downtime_json TEXT;
        ALTER TABLE devices ADD COLUMN unlock_json TEXT;
        """,
        // Parent accounts. password_version signs out that account's sessions when its password changes. Also: the last
        // "Fix time zone!" press per PC.
        """
        CREATE TABLE users (
            id               INTEGER PRIMARY KEY AUTOINCREMENT,
            username         TEXT NOT NULL UNIQUE COLLATE NOCASE,
            email            TEXT,
            password_hash    TEXT NOT NULL,
            is_admin         INTEGER NOT NULL DEFAULT 1,
            password_version INTEGER NOT NULL DEFAULT 1,
            created          TEXT NOT NULL
        );
        DELETE FROM settings WHERE key IN ('parent_password', 'parent_password_version');
        ALTER TABLE devices ADD COLUMN time_zone_fix TEXT;
        """,
        // Conditions rules (type 'conditions', value empty). Per program: last run, safety level and description (not
        // filled in yet). Per PC: the safety defaults' version it has.
        """
        ALTER TABLE rules ADD COLUMN conditions_json TEXT;
        ALTER TABLE inventory ADD COLUMN last_run TEXT;
        ALTER TABLE inventory ADD COLUMN safety_level TEXT;
        ALTER TABLE inventory ADD COLUMN about TEXT;
        ALTER TABLE devices ADD COLUMN safety_defaults INTEGER NOT NULL DEFAULT 0;
        """,
        // Notifications: one row per thing that needs the parent. "Open" ones need an answer until resolved. Delivery and
        // reading are per parent account. key: an open notification that later news updates instead of adding another.
        // Web Push subscriptions: one per browser.
        """
        CREATE TABLE notifications (
            id              TEXT PRIMARY KEY,
            device_id       TEXT REFERENCES devices(id) ON DELETE CASCADE,
            kind            TEXT NOT NULL,
            created         TEXT NOT NULL,
            updated         TEXT NOT NULL,
            title           TEXT NOT NULL,
            body            TEXT,
            request_id      TEXT,
            action_required INTEGER NOT NULL DEFAULT 0,
            resolved_at     TEXT,
            resolution      TEXT,
            key             TEXT,
            data_json       TEXT
        );
        CREATE INDEX notifications_by_updated ON notifications (updated);
        CREATE INDEX notifications_by_request ON notifications (request_id);
        CREATE INDEX notifications_open_by_key ON notifications (key) WHERE resolved_at IS NULL;
        CREATE TABLE notification_status (
            notification_id TEXT NOT NULL REFERENCES notifications(id) ON DELETE CASCADE,
            user_id         INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            delivered_at    TEXT,
            delivered_via   TEXT,
            read_at         TEXT,
            read_via        TEXT,
            PRIMARY KEY (notification_id, user_id)
        );
        CREATE TABLE push_subscriptions (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            user_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            endpoint   TEXT NOT NULL UNIQUE,
            p256dh     TEXT NOT NULL,
            auth       TEXT NOT NULL,
            user_agent TEXT,
            created    TEXT NOT NULL,
            last_sent  TEXT,
            last_error TEXT,
            failures   INTEGER NOT NULL DEFAULT 0
        );
        ALTER TABLE users ADD COLUMN notify_browser INTEGER NOT NULL DEFAULT 1;
        """,
        // Each PC's debugging log and its log settings.
        """
        ALTER TABLE devices ADD COLUMN logging_json TEXT;
        CREATE TABLE device_logs (
            seq       INTEGER PRIMARY KEY AUTOINCREMENT,
            device_id TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            id        TEXT NOT NULL,
            time      TEXT NOT NULL,
            received  TEXT NOT NULL,
            level     TEXT NOT NULL,
            source    TEXT NOT NULL,
            message   TEXT NOT NULL,
            UNIQUE (device_id, id)
        );
        CREATE INDEX device_logs_by_time ON device_logs (device_id, time);
        """,
        // Allowed installs (shown as one app, their rules carry the install's ID), and each PC's provisioned Store apps.
        """
        ALTER TABLE rules ADD COLUMN install_id TEXT;
        CREATE TABLE installs (
            device_id TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            id        TEXT NOT NULL,
            json      TEXT NOT NULL,
            created   TEXT NOT NULL,
            updated   TEXT NOT NULL,
            PRIMARY KEY (device_id, id)
        );
        ALTER TABLE devices ADD COLUMN windows_packages_json TEXT;
        """,
        // Web activity: each site's hourly totals (replaced like screen time) and the searches (kept once by ID). Also each
        // PC's Cloudflare Gateway objects. That row outlives a removed PC on purpose, until Cloudflare deletes its objects.
        """
        CREATE TABLE web_sites (
            device_id  TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            user_sid   TEXT NOT NULL COLLATE NOCASE,
            day        TEXT NOT NULL,
            hour       INTEGER NOT NULL,
            host       TEXT NOT NULL,
            user_name  TEXT,
            pages      INTEGER NOT NULL,
            seconds    INTEGER NOT NULL,
            blocked    INTEGER NOT NULL,
            updated    TEXT NOT NULL,
            PRIMARY KEY (device_id, user_sid, day, hour, host)
        );
        CREATE INDEX web_sites_by_day ON web_sites (day);
        CREATE TABLE web_searches (
            device_id  TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            id         TEXT NOT NULL,
            user_sid   TEXT NOT NULL COLLATE NOCASE,
            user_name  TEXT,
            day        TEXT NOT NULL,
            time       TEXT NOT NULL,
            engine     TEXT NOT NULL,
            query      TEXT NOT NULL,
            PRIMARY KEY (device_id, id)
        );
        CREATE INDEX web_searches_by_time ON web_searches (device_id, time);
        CREATE TABLE gateway_devices (
            device_id      TEXT PRIMARY KEY,
            location_id    TEXT,
            doh_subdomain  TEXT,
            rule_id        TEXT,
            traffic        TEXT,
            version        TEXT,
            since          TEXT,
            block_all      INTEGER NOT NULL DEFAULT 0,
            synced         TEXT,
            error          TEXT,
            error_at       TEXT
        );
        """,
        // What KidsCtrl knows about each website, cached long term so that a site is looked up once: its Cloudflare categories.
        """
        CREATE TABLE site_info (
            host                TEXT PRIMARY KEY,
            categories_json     TEXT,
            categories_source   TEXT,
            categories_at       TEXT,
            description         TEXT,
            description_source  TEXT,
            description_at      TEXT,
            first_seen          TEXT NOT NULL,
            probed_at           TEXT,
            tries               INTEGER NOT NULL DEFAULT 0,
            error               TEXT
        );
        """,
        // When a child was last on each site in the hour. Null in rows from older agents.
        "ALTER TABLE web_sites ADD COLUMN last TEXT;",
        // Synced settings: the family's rules once, here, instead of per PC. The Websites and Downtime settings are in
        // settings too. origin_device/origin_name: the PC a rule came from, not a reference, so a rule outlives its PC.
        // kept_json: for a block made when a PC joined, to keep blocked what another PC blocked.
        """
        CREATE TABLE shared_rules (
            id              TEXT PRIMARY KEY,
            position        INTEGER NOT NULL,
            action          TEXT NOT NULL,
            type            TEXT NOT NULL,
            value           TEXT NOT NULL,
            conditions_json TEXT,
            description     TEXT,
            source          TEXT NOT NULL,
            install_id      TEXT,
            created         TEXT NOT NULL,
            updated         TEXT NOT NULL,
            origin_device   TEXT,
            origin_name     TEXT,
            kept_json       TEXT
        );
        CREATE INDEX shared_rules_by_position ON shared_rules (position);
        """,
        // YouTube videos and songs played, each day's total per account (replaced like screen time).
        """
        CREATE TABLE web_videos (
            device_id  TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            user_sid   TEXT NOT NULL COLLATE NOCASE,
            day        TEXT NOT NULL,
            kind       TEXT NOT NULL,
            video_id   TEXT NOT NULL,
            user_name  TEXT,
            title      TEXT,
            channel    TEXT,
            artist     TEXT,
            album      TEXT,
            seconds    INTEGER NOT NULL,
            last       TEXT,
            updated    TEXT NOT NULL,
            PRIMARY KEY (device_id, user_sid, day, kind, video_id)
        );
        CREATE INDEX web_videos_by_day ON web_videos (device_id, day);
        """,
        // A rescan for the parent to review: the programs it found that were not on the PC's list.
        """
        CREATE TABLE scan_results (
            device_id     TEXT PRIMARY KEY REFERENCES devices(id) ON DELETE CASCADE,
            scanned_at    TEXT NOT NULL,
            programs_json TEXT NOT NULL
        );
        """,
        // A TurnedOff (since, until). NULL = on.
        """
        ALTER TABLE devices ADD COLUMN off_json TEXT;
        """,
        // An allow rule's "and any program it starts" (1, NULL = no). Rules with "startedBy" conditions are deleted.
        """
        ALTER TABLE rules ADD COLUMN allow_children INTEGER;
        ALTER TABLE shared_rules ADD COLUMN allow_children INTEGER;
        DELETE FROM rules WHERE json_extract(conditions_json, '$.startedBy') IS NOT NULL OR json_extract(conditions_json, '$.except.startedBy') IS NOT NULL;
        DELETE FROM shared_rules WHERE json_extract(conditions_json, '$.startedBy') IS NOT NULL OR json_extract(conditions_json, '$.except.startedBy') IS NOT NULL;
        """,
        // A ClientUpdate. NULL = none asked.
        """
        ALTER TABLE devices ADD COLUMN update_json TEXT;
        """,
        // A block rule's "Mute notifications" (1 muted, 0 not, NULL = the default).
        """
        ALTER TABLE rules ADD COLUMN muted INTEGER;
        ALTER TABLE shared_rules ADD COLUMN muted INTEGER;
        """,
        // Time limits. limits_json: the categories (NULL = never set; synced settings use the setting shared_limits).
        // limit_extra_json: the extra time for recent days.
        """
        ALTER TABLE devices ADD COLUMN limits_json TEXT;
        ALTER TABLE devices ADD COLUMN limit_extra_json TEXT;
        """,
        // AI chat. chat_codes: hashes of one-time sign-in codes (2 minutes). chats: one conversation of one account on one
        // PC (hidden = the child removed it, the parents still see it). chat_images: pictures the AI made, with the prompt.
        """
        CREATE TABLE chat_codes (
            code_hash  TEXT PRIMARY KEY,
            device_id  TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            user_sid   TEXT NOT NULL,
            user_name  TEXT,
            expires    TEXT NOT NULL
        );
        CREATE TABLE chats (
            id         TEXT PRIMARY KEY,
            device_id  TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            user_sid   TEXT NOT NULL COLLATE NOCASE,
            user_name  TEXT,
            title      TEXT NOT NULL,
            created    TEXT NOT NULL,
            updated    TEXT NOT NULL,
            hidden     TEXT
        );
        CREATE INDEX chats_by_account ON chats (device_id, user_sid, updated);
        CREATE TABLE chat_messages (
            id       INTEGER PRIMARY KEY AUTOINCREMENT,
            chat_id  TEXT NOT NULL REFERENCES chats(id) ON DELETE CASCADE,
            role     TEXT NOT NULL,
            text     TEXT NOT NULL,
            model    TEXT,
            at       TEXT NOT NULL
        );
        CREATE INDEX chat_messages_by_chat ON chat_messages (chat_id, id);
        CREATE TABLE chat_images (
            id          TEXT PRIMARY KEY,
            message_id  INTEGER NOT NULL REFERENCES chat_messages(id) ON DELETE CASCADE,
            mime        TEXT NOT NULL,
            prompt      TEXT,
            data        BLOB NOT NULL
        );
        CREATE INDEX chat_images_by_message ON chat_images (message_id);
        """,
        // The Code Lab. chats.program: the chat's program (answers is unused). chat_messages.kind 'help': the child pressed
        // Help!. code: the program sent with the child's message, or the one the AI put in the editor. output: the last Run's.
        """
        ALTER TABLE chats ADD COLUMN program TEXT;
        ALTER TABLE chats ADD COLUMN answers TEXT;
        ALTER TABLE chat_messages ADD COLUMN kind TEXT;
        ALTER TABLE chat_messages ADD COLUMN code TEXT;
        ALTER TABLE chat_messages ADD COLUMN output TEXT;
        """,
        // Each parent account's view, 'simple' or 'advanced'. The first-run setup makes new accounts simple.
        """
        ALTER TABLE users ADD COLUMN view_mode TEXT NOT NULL DEFAULT 'advanced';
        """,
        // Getting started flags per parent account, and 'complete' once every step was done.
        """
        CREATE TABLE onboarding_flags (
            user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            flag    TEXT NOT NULL,
            PRIMARY KEY (user_id, flag)
        );
        INSERT INTO onboarding_flags (user_id, flag) SELECT id, 'complete' FROM users;
        """,
        // What the AI said about each app, once for all PCs. key: AppFolder.Key in any account's profile. category:
        // ProgramCategories' number. due: a new install waits until then, then goes before the backlog.
        """
        CREATE TABLE app_info (
            key          TEXT PRIMARY KEY,
            category     INTEGER,
            confidence   REAL,
            description  TEXT,
            website      TEXT,
            model        TEXT,
            at           TEXT,
            due          TEXT,
            tried_at     TEXT,
            error        TEXT
        );
        """,
        // When a parent last asked KidsCtrl to install Firefox on the PC.
        """
        ALTER TABLE devices ADD COLUMN install_firefox_at TEXT;
        """,
        // Parents sign in with their email: the username column becomes the email. An account without an email keeps its
        // old username there (it cannot sign in any more; another parent can remove it). An empty password_hash: an
        // invited parent who has not chosen a password yet. password_resets: the links in the password reset and
        // invitation emails, by the SHA-256 of their token.
        """
        UPDATE users SET username = email WHERE email IS NOT NULL AND email <> '';
        ALTER TABLE users DROP COLUMN email;
        ALTER TABLE users RENAME COLUMN username TO email;
        CREATE TABLE password_resets (
            token_hash TEXT PRIMARY KEY,
            user_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            created    TEXT NOT NULL,
            expires    TEXT NOT NULL
        );
        """,
        // Two-step sign-in (Totp). mfa_secret: null = off. mfa_pending: the secret shown by Turn on, until its first code.
        // mfa_last_step: the time step of the last code used, so that each code works once.
        """
        ALTER TABLE users ADD COLUMN mfa_secret BLOB;
        ALTER TABLE users ADD COLUMN mfa_pending BLOB;
        ALTER TABLE users ADD COLUMN mfa_last_step INTEGER NOT NULL DEFAULT 0;
        """,
    ];
}
