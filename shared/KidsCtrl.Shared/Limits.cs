using System.Text.Json.Serialization;

namespace KidsCtrl.Shared;

/// <summary>
/// Time limits: minutes a day per category of programs and websites, for each child account. A program counts while its
/// window is in front and the PC is in use, a website while its Firefox tab is in front. At the limit, the category's
/// programs close and its websites are blocked until the next day, unless a parent gives extra time. Downtime always wins.
/// </summary>
public sealed class LimitSettings
{
    public List<LimitCategory> Categories { get; set; } = new();
    /// <summary>Extra time for recent days. Set by the server.</summary>
    public List<ExtraTime> Extra { get; set; } = new();

    /// <summary>Only what the parent edits (what the server stores per PC or shares).</summary>
    public LimitSettings CategoriesOnly() => new() { Categories = KcJson.Deserialize<List<LimitCategory>>(KcJson.Serialize(Categories)) ?? new() };
}

public sealed class LimitCategory
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>By weekday ("mon" .. "sun"). A missing day, or 1440 (24 hours), has no limit.</summary>
    public Dictionary<string, int> Week { get; set; } = new();
    /// <summary>By app, as the Programs tab groups them (<see cref="AppFolders"/>).</summary>
    public List<LimitApp> Apps { get; set; } = new();
    /// <summary>
    /// A name covers its subdomains, unless a subdomain is in a category of its own. See <see cref="LimitRules.CategoriesOfHost"/>.
    /// </summary>
    public List<string> Sites { get; set; } = new();
}

public sealed class LimitApp
{
    /// <summary>
    /// <see cref="AppFolder.Key"/>: "package:" + the package family name, or the install folder in lower case ending in
    /// '\' ("c:\users\*\…" for an app in any account's profile).
    /// </summary>
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class ExtraTime
{
    /// <summary>The request it answered, or a new ID for the page's Add time.</summary>
    public string Id { get; set; } = "";
    public string UserSid { get; set; } = "";
    public string CategoryId { get; set; } = "";
    /// <summary>yyyy-MM-dd on the limits' clock (<see cref="LimitRules.Zone"/>).</summary>
    public string Day { get; set; } = "";
    /// <summary><see cref="LimitRules.RestOfDay"/> = no limit for the rest of the day.</summary>
    public int Minutes { get; set; }
}

/// <summary>Where one child's category stands today.</summary>
public sealed class LimitState
{
    public string CategoryId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? UserSid { get; set; }
    public string? UserName { get; set; }
    /// <summary>Includes the extra time given today.</summary>
    public int LimitMinutes { get; set; }
    public int ExtraMinutes { get; set; }
    public long UsedSeconds { get; set; }
    /// <summary>The category's programs are closed and its websites blocked.</summary>
    public bool Reached { get; set; }

    /// <summary>long.MaxValue with "rest of the day".</summary>
    [JsonIgnore]
    public long LeftSeconds => ExtraMinutes >= LimitRules.RestOfDay ? long.MaxValue : Math.Max(0, (LimitMinutes + ExtraMinutes) * 60L - UsedSeconds);
}

public static class LimitRules
{
    public const int RestOfDay = 24 * 60;
    /// <summary>Minutes a parent can give when a child asks for more time.</summary>
    public static readonly int[] ExtraChoices = [5, 15, 30, 60, RestOfDay];
    public static readonly TimeSpan[] Warnings = DowntimeRules.Warnings;
    /// <summary>
    /// How long a program has to close itself after a polite request (so that a game can save) before the guard ends it.
    /// </summary>
    public static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(30);
    public const int MaxCategories = 30, MaxApps = 500, MaxSites = 500, MaxName = 60;

    /// <summary>
    /// Downtime's pinned time zone, else the family's, else the PC's. A child who changes Windows' time zone does not get a new day.
    /// </summary>
    public static TimeZoneInfo Zone(Policy? p, TimeZoneInfo pcZone)
    {
        if (p?.Downtime is { } d) return DowntimeRules.Zone(d, pcZone);
        if (p?.Family?.TimeZone is { Length: > 0 } family)
            try { return TimeZoneInfo.FindSystemTimeZoneById(family); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        return pcZone;
    }

    public static string Today(DateTimeOffset now, TimeZoneInfo zone) => UsageRules.Day(TimeZoneInfo.ConvertTime(now, zone).DateTime);

    /// <summary>Null when that day has no limit (24 hours is none).</summary>
    public static int? LimitOn(LimitCategory c, DateTimeOffset now, TimeZoneInfo zone)
    {
        var day = DowntimeRules.Days[DowntimeRules.DayIndex(TimeZoneInfo.ConvertTime(now, zone).DayOfWeek)];
        return c.Week.TryGetValue(day, out var m) && m < RestOfDay ? m : null;
    }

    /// <summary>The host in lower case without "www.". Null if it is not a website.</summary>
    public static string? Site(string? entry)
    {
        var s = (entry ?? "").Trim().ToLowerInvariant();
        if (s.Contains("://")) s = s[(s.IndexOf("://", StringComparison.Ordinal) + 3)..];
        s = s.Split('/', '?', '#')[0];
        return s.Contains('.') ? WebActivityRules.Host(s) : null;
    }

    /// <summary>The site itself or a subdomain of it.</summary>
    public static bool CoversHost(string site, string host)
    {
        host = WebActivityRules.Host(host) ?? "";
        return host.Length > 0 && (host == site || host.EndsWith("." + site, StringComparison.Ordinal));
    }

    /// <summary>
    /// The categories with the most specific entry that covers the host. So music.youtube.com in "Music" is not in
    /// "Videos" with youtube.com. The same entry in two categories counts in both.
    /// </summary>
    public static List<LimitCategory> CategoriesOfHost(IEnumerable<LimitCategory> categories, string host)
    {
        int best = -1;
        var owners = new List<LimitCategory>();
        foreach (var c in categories)
        {
            var length = c.Sites.Where(s => CoversHost(s, host)).Select(s => s.Length).DefaultIfEmpty(-1).Max();
            if (length < 0 || length < best) continue;
            if (length > best) { best = length; owners.Clear(); }
            owners.Add(c);
        }
        return owners;
    }

    /// <summary>The program's app, and the same app in any account's profile.</summary>
    public static HashSet<string> AppKeys(string path, string? packageFamilyName) =>
        [AppFolders.Of(path, packageFamilyName).Key, AppFolders.Of(WinPath.AnyAccount(path), packageFamilyName).Key];

    public static bool CoversApp(LimitCategory c, HashSet<string> appKeys) => c.Apps.Any(a => appKeys.Contains(a.Key));

    /// <summary>Null when the day has no limit.</summary>
    public static LimitState? State(LimitCategory c, DateTimeOffset now, TimeZoneInfo zone, long usedMs, int extraMinutes)
    {
        if (LimitOn(c, now, zone) is not { } limit) return null;
        var s = new LimitState
        {
            CategoryId = c.Id, Name = c.Name, LimitMinutes = limit, ExtraMinutes = Math.Min(extraMinutes, RestOfDay), UsedSeconds = usedMs / 1000,
        };
        s.Reached = s.LeftSeconds <= 0;
        return s;
    }

    public static string Minutes(int m) => m >= RestOfDay ? "the rest of the day" : m % 60 == 0 ? (m == 60 ? "1 hour" : $"{m / 60} hours") : $"{m} min";
}
