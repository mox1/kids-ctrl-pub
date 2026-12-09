using System.Globalization;

namespace KidsCtrl.Shared;

/// <summary>
/// Screen time and program time. The tray samples the child's session every <see cref="SampleInterval"/>, and the
/// service counts each sample in agent.db and reports hourly totals. Only programs with a taskbar window count.
/// </summary>
public static class UsageRules
{
    /// <summary>
    /// Used for reporting only. Longer is cheaper but coarser: a program used for less than this may not count, and a
    /// switch moves up to this much time from one program to the other.
    /// </summary>
    public static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(30);
    /// <summary>An older tray sample is stale: the session counts as "helper not running". One missed sample is fine.</summary>
    public static readonly TimeSpan SampleFresh = SampleInterval * 2.5;
    /// <summary>
    /// No keyboard or mouse input for this long: the PC is idle and no time counts, unless a video or a full-screen
    /// program keeps it in use.
    /// </summary>
    public static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(5);
    /// <summary>A longer gap between counts means the PC slept or the service stopped. Nothing is counted for it.</summary>
    public static readonly TimeSpan MaxGap = SampleInterval * 3;
    /// <summary>More is not a real desktop.</summary>
    public const int MaxWindows = 64;

    public const string DayFormat = "yyyy-MM-dd";

    public static string Day(DateTime local) => local.ToString(DayFormat, CultureInfo.InvariantCulture);

    public static bool TryParseDay(string? s, out DateOnly day) =>
        DateOnly.TryParseExact(s, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
}

/// <summary>tray → service: what the child's session looks like.</summary>
public sealed class UsageSample
{
    public long IdleMs { get; set; }
    /// <summary>A full-screen program (game, video, presentation) is in front.</summary>
    public bool Fullscreen { get; set; }
    /// <summary>The service looks up each process itself. The tray only names it.</summary>
    public List<UsageWindow> Windows { get; set; } = new();
}

public sealed class UsageWindow
{
    public int Pid { get; set; }
    /// <summary>
    /// For a Store app whose process cannot be found from the window (a minimized app): the service finds it by AUMID.
    /// </summary>
    public string? Aumid { get; set; }
    /// <summary>This window, or a dialog it owns, is in front.</summary>
    public bool Foreground { get; set; }
}

/// <summary>
/// Hourly totals in the PC's local time. Each row is the whole total of its hour so far, so a resent row replaces what
/// the server has.
/// </summary>
public sealed class UsageReport
{
    public List<ScreenTimeRow> Screen { get; set; } = new();
    public List<ProgramTimeRow> Programs { get; set; } = new();
    public List<SiteTimeRow> Sites { get; set; } = new();
    /// <summary>Each is kept once by its ID.</summary>
    public List<SearchRow> Searches { get; set; } = new();
    /// <summary>Per day.</summary>
    public List<VideoTimeRow> Videos { get; set; } = new();
}

public sealed class ScreenTimeRow
{
    /// <summary>The PC's local date, yyyy-MM-dd.</summary>
    public string Day { get; set; } = "";
    /// <summary>The PC's local hour, 0-23.</summary>
    public int Hour { get; set; }
    public string UserSid { get; set; } = "";
    public string? UserName { get; set; }
    /// <summary>Seconds the account was signed in, unlocked and in use.</summary>
    public long Active { get; set; }
    /// <summary>Part of <see cref="Active"/> while the tray was not running, so there are no program details for it.</summary>
    public long Untracked { get; set; }
}

public sealed class ProgramTimeRow
{
    public string Day { get; set; } = "";
    public int Hour { get; set; }
    public string UserSid { get; set; } = "";
    public string Path { get; set; } = "";
    public string? Title { get; set; }
    /// <summary>Seconds its window was in front while the PC was in use.</summary>
    public long Used { get; set; }
    /// <summary>Seconds it had a taskbar window while the PC was in use.</summary>
    public long Open { get; set; }
}

/// <summary>
/// What the Firefox extension saw a child do. Only the site's host is kept, never the page's address. Searches keep the
/// words searched for.
/// </summary>
public static class WebActivityRules
{
    /// <summary>How often the extension adds the time of the tab in front (while the child is not idle, or it plays sound).</summary>
    public static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan SendInterval = TimeSpan.FromMinutes(1);
    public const int MaxHost = 253;
    public const int MaxQuery = 300;
    public const int MaxEngine = 40;
    /// <summary>For a title, and for a channel, artist or album.</summary>
    public const int MaxTitle = 300;
    public const int MaxName = 200;
    /// <summary>A minute's sending, or what Firefox saved up while it could not send.</summary>
    public const int MaxVideoSeconds = 3600;
    public const int MaxPerMessage = 200;

    /// <summary>Lower case, no trailing dot, no "www.".</summary>
    public static string? Host(string? host)
    {
        var h = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (h.StartsWith("www.") && h.IndexOf('.', 4) > 0) h = h[4..];
        if (h.Length is 0 or > MaxHost || h.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '[' or ']'))) return null;
        return h;
    }

    /// <summary>A YouTube video ID: 11 letters, digits, '-' or '_'.</summary>
    public static bool IsVideoId(string? id) =>
        id is { Length: 11 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>"video" or "music", or null for anything else.</summary>
    public static string? VideoKind(string? kind) => kind?.Trim().ToLowerInvariant() is VideoKinds.Video or VideoKinds.Music ? kind.Trim().ToLowerInvariant() : null;

    public static string? Clip(string? s, int max)
    {
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        return s.Length > max ? s[..max] : s;
    }
}

/// <summary>extension → agent: the sites and searches counted since the last message (one Firefox, one user).</summary>
public sealed class WebActivity
{
    public List<WebActivitySite> Sites { get; set; } = new();
    public List<WebActivitySearch> Searches { get; set; } = new();
    public List<WebActivityVideo> Videos { get; set; } = new();
}

/// <summary>On YouTube (or an embedded YouTube player) or on YouTube Music.</summary>
public static class VideoKinds
{
    public const string Video = "video";
    public const string Music = "music";
}

/// <summary>Played time since the last message.</summary>
public sealed class WebActivityVideo
{
    public string VideoId { get; set; } = "";
    public string Kind { get; set; } = VideoKinds.Video;
    public string? Title { get; set; }
    public string? Channel { get; set; }
    /// <summary>YouTube Music only.</summary>
    public string? Artist { get; set; }
    public string? Album { get; set; }
    /// <summary>Pauses, ads and muted autoplay previews do not count.</summary>
    public int Seconds { get; set; }
    public DateTimeOffset? Last { get; set; }
}

public sealed class WebActivitySite
{
    public string Host { get; set; } = "";
    /// <summary>Each page load, and each new page of a site that changes pages without a load.</summary>
    public int Pages { get; set; }
    /// <summary>Seconds its tab was in front while the child used Firefox.</summary>
    public int Seconds { get; set; }
    public int Blocked { get; set; }
    /// <summary>A page opened, a blocked try, or time counted. Null from an older extension.</summary>
    public DateTimeOffset? Last { get; set; }
}

public sealed class WebActivitySearch
{
    public DateTimeOffset Time { get; set; }
    /// <summary>google, bing, duckduckgo, yahoo, ecosia, brave, startpage, yandex, youtube.</summary>
    public string Engine { get; set; } = "";
    public string Query { get; set; } = "";
}

/// <summary>One site, one account, one hour of the PC's local time.</summary>
public sealed class SiteTimeRow
{
    public string Day { get; set; } = "";
    public int Hour { get; set; }
    public string UserSid { get; set; } = "";
    public string? UserName { get; set; }
    public string Host { get; set; } = "";
    public long Pages { get; set; }
    public long Seconds { get; set; }
    public long Blocked { get; set; }
    /// <summary>Null from an older agent.</summary>
    public DateTimeOffset? Last { get; set; }
}

/// <summary>The day's total for one video or song, one account, one day of the PC's local time.</summary>
public sealed class VideoTimeRow
{
    public string Day { get; set; } = "";
    public string UserSid { get; set; } = "";
    public string? UserName { get; set; }
    public string VideoId { get; set; } = "";
    public string Kind { get; set; } = VideoKinds.Video;
    public string? Title { get; set; }
    public string? Channel { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public long Seconds { get; set; }
    public DateTimeOffset? Last { get; set; }
}

public sealed class SearchRow
{
    /// <summary>Made by the PC, so that a search sent twice is kept once.</summary>
    public string Id { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    /// <summary>The PC's local date of <see cref="Time"/>, yyyy-MM-dd.</summary>
    public string Day { get; set; } = "";
    public string UserSid { get; set; } = "";
    public string? UserName { get; set; }
    public string Engine { get; set; } = "";
    public string Query { get; set; } = "";
}
