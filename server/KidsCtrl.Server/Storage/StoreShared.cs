using System.Globalization;
using KidsCtrl.Shared;
using Microsoft.Data.Sqlite;

namespace KidsCtrl.Server.Storage;

/// <summary>Synced mode only.</summary>
public sealed class SharedSettings
{
    public WebSettings Web { get; set; } = InitialPolicyBuilder.DefaultWeb();
    public YouTubeSettings YouTube { get; set; } = new();
    /// <summary>Schedule fields only. Null = never set up.</summary>
    public DowntimeSettings? Downtime { get; set; }
    /// <summary>Null = never set up.</summary>
    public LimitSettings? Limits { get; set; }
}

/// <summary>
/// A block KidsCtrl made when a PC joined (synced mode): the program was blocked on another PC because nothing allowed it,
/// and the joining PC's rules would have allowed it everywhere. The parent's "no" stands until they review it.
/// </summary>
public sealed class KeptBlock
{
    /// <summary>Its name and path on the PC that had it blocked.</summary>
    public string Program { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>The PC that had it blocked, and the PC that joined.</summary>
    public string BlockedOn { get; set; } = "";
    public string Joined { get; set; } = "";
    public string? JoinedId { get; set; }
    /// <summary>A parent denied a child's request for it there. Otherwise it was only never allowed.</summary>
    public bool Denied { get; set; }
    /// <summary>
    /// For a block on the joining PC's own copy in another place: where that copy is. <see cref="Path"/> is the other PC's.
    /// </summary>
    public string? Copy { get; set; }
    /// <summary>The joining PC's rule that would have allowed it, as text.</summary>
    public string? AllowedBy { get; set; }
    public DateTimeOffset At { get; set; }
    /// <summary>When a parent chose to keep it blocked (or edited the rule). Null = not reviewed yet.</summary>
    public DateTimeOffset? ReviewedAt { get; set; }
}

/// <summary>Synced mode: the PC a shared rule came from and its name then, and why for a kept block.</summary>
public sealed record RuleOrigin(string? DeviceId, string? DeviceName, DateTimeOffset Created, KeptBlock? Kept);

public sealed partial class Store
{
    /// <summary>
    /// "1": one set of rules, website and downtime settings for all PCs. "0" or no value: each PC has its own. Chosen once,
    /// in the welcome wizard.
    /// </summary>
    public const string SyncSetting = "sync_settings";
    const string SharedWebSetting = "shared_web", SharedYouTubeSetting = "shared_youtube", SharedDowntimeSetting = "shared_downtime";
    public const string SharedLimitsSetting = "shared_limits";
    const string SharedSafetySetting = "shared_safety_defaults";

    public bool Synced(Tx? tx = null) => GetSetting(SyncSetting, tx) == "1";

    /// <summary>Null while it has not been made.</summary>
    public bool? SyncChoice(Tx? tx = null) => GetSetting(SyncSetting, tx) switch { "1" => true, "0" => false, _ => null };

    public SharedSettings GetShared(Tx? tx = null) => With(tx, t => new SharedSettings
    {
        Web = GetSetting(SharedWebSetting, t) is { } w ? KcJson.Deserialize<WebSettings>(w) ?? InitialPolicyBuilder.DefaultWeb() : InitialPolicyBuilder.DefaultWeb(),
        YouTube = GetSetting(SharedYouTubeSetting, t) is { } y ? KcJson.Deserialize<YouTubeSettings>(y) ?? new() : new(),
        Downtime = GetSetting(SharedDowntimeSetting, t) is { } d ? KcJson.Deserialize<DowntimeSettings>(d) : null,
        Limits = GetSetting(SharedLimitsSetting, t) is { } l ? KcJson.Deserialize<LimitSettings>(l) : null,
    });

    public void SaveShared(SharedSettings s, Tx? tx = null) => With(tx, t =>
    {
        SetSetting(SharedWebSetting, J(s.Web), t);
        // An extension file's path stays per PC.
        var yt = KcJson.Deserialize<YouTubeSettings>(J(s.YouTube))!;
        yt.ExtensionXpiPath = null;
        SetSetting(SharedYouTubeSetting, J(yt), t);
        if (s.Downtime is null) DeleteSetting(SharedDowntimeSetting, t);
        else SetSetting(SharedDowntimeSetting, J(s.Downtime.ScheduleOnly()), t);
        if (s.Limits is null) DeleteSetting(SharedLimitsSetting, t);
        else SetSetting(SharedLimitsSetting, J(s.Limits.CategoriesOnly()), t);
    });

    /// <summary>In synced mode a PC keeps only its own extension file path.</summary>
    static YouTubeSettings OwnYouTube(YouTubeSettings y) => new() { ExtensionXpiPath = y.ExtensionXpiPath };

    /// <summary>Each PC gets its own copy to change.</summary>
    List<DeviceRow> WithShared(List<DeviceRow> devices, Tx t)
    {
        if (devices.Count == 0 || !Synced(t)) return devices;
        var web = GetSetting(SharedWebSetting, t);
        var youTube = GetSetting(SharedYouTubeSetting, t);
        var downtime = GetSetting(SharedDowntimeSetting, t);
        var limits = GetSetting(SharedLimitsSetting, t);
        int safety = int.TryParse(GetSetting(SharedSafetySetting, t), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;
        foreach (var d in devices)
        {
            var xpi = d.YouTube.ExtensionXpiPath;
            d.Web = web is null ? InitialPolicyBuilder.DefaultWeb() : KcJson.Deserialize<WebSettings>(web) ?? InitialPolicyBuilder.DefaultWeb();
            d.YouTube = youTube is null ? new() : KcJson.Deserialize<YouTubeSettings>(youTube) ?? new();
            d.YouTube.ExtensionXpiPath = xpi;
            d.Downtime = downtime is null ? null : KcJson.Deserialize<DowntimeSettings>(downtime);
            d.Limits = limits is null ? null : KcJson.Deserialize<LimitSettings>(limits);
            d.SafetyDefaults = safety;
        }
        return devices;
    }

    // ------------------------------------------------------------------ shared rules: where they came from

    static RuleOrigin MapOrigin(SqliteDataReader r) =>
        new(Str(r, "origin_device"), Str(r, "origin_name"), ParseTs((string)r["created"]), Json<KeptBlock>(r, "kept_json"));

    /// <summary>By rule ID. Empty when each PC has its own rules.</summary>
    public Dictionary<string, RuleOrigin> GetRuleOrigins(Tx? tx = null) => With(tx, t => !Synced(t) ? new Dictionary<string, RuleOrigin>()
        : t.Query("SELECT id, origin_device, origin_name, created, kept_json FROM shared_rules", r => ((string)r["id"], MapOrigin(r)))
            .ToDictionary(x => x.Item1, x => x.Item2));

    public RuleOrigin? GetRuleOrigin(string ruleId, Tx? tx = null) => With(tx, t => !Synced(t) ? null
        : t.Query("SELECT id, origin_device, origin_name, created, kept_json FROM shared_rules WHERE id = $id", MapOrigin, ("$id", ruleId)).FirstOrDefault());

    /// <summary>Why KidsCtrl made the rule when a PC joined, or that a parent reviewed it.</summary>
    public bool SetRuleKept(string ruleId, KeptBlock kept, Tx? tx = null) =>
        With(tx, t => t.Exec("UPDATE shared_rules SET kept_json = $k WHERE id = $id", ("$id", ruleId), ("$k", J(kept))) > 0);

    /// <summary>For the Rules page's count under House rules.</summary>
    public int CountKeptToReview(Tx? tx = null) => With(tx, t => !Synced(t) ? 0
        : t.Query("SELECT kept_json FROM shared_rules WHERE kept_json IS NOT NULL", r => Json<KeptBlock>(r, "kept_json")).Count(k => k is { ReviewedAt: null }));

    /// <summary>Programs whose request a parent denied on the PC.</summary>
    public HashSet<string> DeniedPrograms(string deviceId, Tx? tx = null) => With(tx, t =>
        t.Query("SELECT request_json FROM requests WHERE device_id = $d AND status = 'denied'",
                r => KcJson.Deserialize<UnblockRequest>((string)r["request_json"]), ("$d", deviceId))
            .Where(q => q is { IsProgram: true } && !string.IsNullOrWhiteSpace(q.Program.Path))
            .Select(q => q!.Program.Path).ToHashSet(StringComparer.OrdinalIgnoreCase));
}
