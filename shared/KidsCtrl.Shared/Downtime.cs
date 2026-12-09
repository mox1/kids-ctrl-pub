using System.Globalization;
using System.Text.Json.Serialization;

namespace KidsCtrl.Shared;

/// <summary>
/// Downtime: the hours a PC cannot be used. The parent paints the times the PC <b>can</b> be used. During downtime
/// every child account gets the downtime screen, which the unlock password or an approved "Ask to unlock" lifts for a
/// while. Parent accounts are never locked.
/// </summary>
public sealed class DowntimeSettings
{
    public bool Enabled { get; set; }
    /// <summary>
    /// Pinned on the parent page so that a child who changes Windows' time zone does not move the schedule. Windows' ID
    /// or the IANA ID: a reader uses whichever its platform knows. Neither = the PC's own time zone.
    /// </summary>
    public string? TimeZone { get; set; }
    public string? TimeZoneIana { get; set; }
    /// <summary>For people, for example "(UTC-05:00) Eastern Time (US &amp; Canada)".</summary>
    public string? TimeZoneName { get; set; }
    /// <summary>
    /// Usable times per day ("mon" .. "sun"): "HH:mm-HH:mm" in 15-minute steps, end up to 24:00. A missing day is
    /// downtime all day. Monday 20:00-24:00 and Tuesday 00:00-01:00 are one evening.
    /// </summary>
    public Dictionary<string, List<string>> Week { get; set; } = new();

    // Set by the server when it builds the policy, not part of the parent's schedule:

    /// <summary>A parent unlocked the PC until this time.</summary>
    public DateTimeOffset? UnlockedUntil { get; set; }
    public string? UnlockNote { get; set; }
    /// <summary>
    /// A parent's Lock: unlocks given on the PC before this time end at this time. It is the lock's start, so a lock
    /// "in 5 minutes" leaves a running unlock those 5 minutes.
    /// </summary>
    public DateTimeOffset? GrantsRevokedAt { get; set; }
    /// <summary>
    /// A parent's Lock: locked from this time, schedule or not, until <see cref="LockUntil"/> (null = until a parent
    /// ends it). Unlocks given after the lock count as during downtime.
    /// </summary>
    public DateTimeOffset? LockFrom { get; set; }
    public DateTimeOffset? LockUntil { get; set; }
    /// <summary>See <see cref="PasswordHash"/>. Null = none set, so the password button is off.</summary>
    public string? UnlockPasswordHash { get; set; }

    /// <summary>Only the parent's schedule (what the server stores per PC).</summary>
    public DowntimeSettings ScheduleOnly() => new()
    {
        Enabled = Enabled, TimeZone = TimeZone, TimeZoneIana = TimeZoneIana, TimeZoneName = TimeZoneName,
        Week = Week.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
    };
}

/// <summary>An unlock given on the PC with the unlock password. Kept in agent.db.</summary>
public sealed class DowntimeGrant
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset Until { get; set; }
    public string Source { get; set; } = DowntimeRules.ByPassword;
    public string? UserSid { get; set; }
    public string? UserName { get; set; }
}

/// <summary>Worked out by <see cref="DowntimeRules.Evaluate"/>.</summary>
public sealed class DowntimeState
{
    public bool Enabled { get; set; }
    /// <summary>The PC is locked for children now.</summary>
    public bool Active { get; set; }
    /// <summary>The schedule says downtime now. The PC is locked unless an unlock runs.</summary>
    public bool Scheduled { get; set; }
    /// <summary>A parent's lock covers now. The PC is locked unless an unlock runs.</summary>
    public bool Locked { get; set; }
    /// <summary>A coming or running parent's lock: from, and until (null = until a parent ends it).</summary>
    public DateTimeOffset? LockFrom { get; set; }
    public DateTimeOffset? LockUntil { get; set; }
    /// <summary>While a parent's lock is coming: when the PC can be used again after it (null = not within a week).</summary>
    public DateTimeOffset? AvailableAgain { get; set; }
    /// <summary>A running unlock: until when, and who gave it (<see cref="DowntimeRules.ByParent"/> or <see cref="DowntimeRules.ByPassword"/>).</summary>
    public DateTimeOffset? UnlockedUntil { get; set; }
    public string? UnlockedBy { get; set; }
    /// <summary>
    /// When <see cref="Active"/> changes next. Null = not within the next week.
    /// </summary>
    public DateTimeOffset? Next { get; set; }
    /// <summary>While the schedule says downtime: when it ends (null = not within the next week).</summary>
    public DateTimeOffset? ScheduledEnd { get; set; }

    [JsonIgnore]
    public bool UnlockRunning => UnlockedUntil != null;

    /// <summary>A parent's lock starts later.</summary>
    [JsonIgnore]
    public bool LockComing => LockFrom != null && !Locked;
}

/// <summary>The time zone of the PC's Windows.</summary>
public sealed class ZoneInfo
{
    /// <summary>For example "Eastern Standard Time".</summary>
    public string Id { get; set; } = "";
    /// <summary>For example "America/New_York", when Windows can name it.</summary>
    public string? Iana { get; set; }
    public string? Name { get; set; }
}

/// <summary>Downtime rules for both the server and the agent.</summary>
public static class DowntimeRules
{
    /// <summary>In minutes.</summary>
    public const int Step = 15;
    public const int SlotsPerDay = 24 * 60 / Step;
    public static readonly string[] Days = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];
    public static readonly string[] DayNames = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];

    public const string ByParent = "parent";
    public const string ByPassword = "password";

    /// <summary>Warnings before downtime starts (or an unlock ends).</summary>
    public static readonly TimeSpan[] Warnings = [TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1)];
    public static readonly TimeSpan MaxUnlock = TimeSpan.FromHours(24);
    /// <summary>The longest unlock the password gives on the PC.</summary>
    public static readonly TimeSpan MaxPasswordUnlock = TimeSpan.FromHours(12);
    static readonly TimeSpan Horizon = TimeSpan.FromDays(8);
    /// <summary>"Allow until downtime" lasts at most this long.</summary>
    public static readonly TimeSpan MaxTemporaryAllow = TimeSpan.FromHours(12);

    /// <summary>
    /// When a program allowed "until downtime" stops being allowed: the next downtime start (or the running unlock's end),
    /// at most <see cref="MaxTemporaryAllow"/> from now. The PC also ends it when a lock starts early or the PC restarts.
    /// </summary>
    public static DateTimeOffset TemporaryAllowEnd(DowntimeState? state, DateTimeOffset now)
    {
        var max = now + MaxTemporaryAllow;
        return state is { Enabled: true, Active: false, Next: { } next } && next > now && next < max ? next : max;
    }

    public const int MinPasswordLength = 4;
    public const int MaxPasswordLength = 200;
    /// <summary>Wrong passwords allowed before the PC makes the child wait.</summary>
    public const int FreeTries = 5;

    /// <summary>1 minute, doubling, at most 30.</summary>
    public static TimeSpan Lockout(int failures) =>
        failures < FreeTries ? TimeSpan.Zero : TimeSpan.FromMinutes(Math.Min(30, 1 << Math.Min(failures - FreeTries, 5)));

    /// <summary>Monday = 0 .. Sunday = 6.</summary>
    public static int DayIndex(DayOfWeek d) => ((int)d + 6) % 7;

    // ------------------------------------------------------------------ the schedule

    /// <summary>"07:00-08:00" as minutes of the day. The end can be 24:00.</summary>
    public static bool TryParseWindow(string? s, out int start, out int end)
    {
        start = end = 0;
        var parts = s?.Split('-', StringSplitOptions.TrimEntries);
        return parts is { Length: 2 } && TryParseTime(parts[0], out start) && TryParseTime(parts[1], out end);
    }

    static bool TryParseTime(string s, out int minutes)
    {
        minutes = 0;
        var hm = s.Split(':');
        if (hm.Length != 2 || !int.TryParse(hm[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(hm[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m) || m > 59 || h > 24) return false;
        minutes = h * 60 + m;
        return minutes <= 24 * 60;
    }

    public static string Window(int start, int end) => $"{Time(start)}-{Time(end)}";

    static string Time(int minutes) => $"{minutes / 60:00}:{minutes % 60:00}";

    /// <summary>
    /// Known days only, windows checked, sorted and joined where they touch. Throws <see cref="FormatException"/> with a
    /// message for the parent.
    /// </summary>
    public static Dictionary<string, List<string>> NormalizeWeek(Dictionary<string, List<string>>? week)
    {
        var parsed = new List<(int Start, int End)>[7];
        foreach (var (key, windows) in week ?? new())
        {
            int index = Array.IndexOf(Days, key.Trim().ToLowerInvariant());
            if (index < 0) throw new FormatException($"“{key}” isn't a day. Use mon, tue, wed, thu, fri, sat or sun.");
            foreach (var w in windows ?? [])
            {
                if (!TryParseWindow(w, out var start, out var end))
                    throw new FormatException($"{DayNames[index]}: “{w}” isn't a time range like 07:00-08:00.");
                if (start % Step != 0 || end % Step != 0)
                    throw new FormatException($"{DayNames[index]}: {w} — times go in steps of {Step} minutes (like 07:15 or 07:30).");
                if (start >= end) throw new FormatException($"{DayNames[index]}: {w} ends before it starts.");
                (parsed[index] ??= new()).Add((start, end));
            }
        }
        var result = new Dictionary<string, List<string>>();
        for (int d = 0; d < 7; d++)
        {
            if (parsed[d] is null) continue;
            var merged = new List<(int Start, int End)>();
            foreach (var w in parsed[d].OrderBy(w => w.Start))
                if (merged.Count > 0 && w.Start <= merged[^1].End) merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, w.End));
                else merged.Add(w);
            result[Days[d]] = merged.Select(w => Window(w.Start, w.End)).ToList();
        }
        return result;
    }

    /// <summary>7 × 96 quarter hours, Monday first. true = can use.</summary>
    public static bool[] Slots(Dictionary<string, List<string>> week)
    {
        var slots = new bool[7 * SlotsPerDay];
        for (int d = 0; d < 7; d++)
        {
            if (!week.TryGetValue(Days[d], out var windows)) continue;
            foreach (var w in windows)
                if (TryParseWindow(w, out var start, out var end))
                    for (int m = start; m < end && m < 24 * 60; m += Step) slots[d * SlotsPerDay + m / Step] = true;
        }
        return slots;
    }

    static bool CanUse(bool[] slots, DateTime local) =>
        slots[DayIndex(local.DayOfWeek) * SlotsPerDay + (local.Hour * 60 + local.Minute) / Step];

    public static TimeZoneInfo Zone(DowntimeSettings s, TimeZoneInfo fallback)
    {
        foreach (var id in new[] { s.TimeZone, s.TimeZoneIana })
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return fallback;
    }

    /// <summary>"Mon–Fri 07:00–08:00, 15:00–20:00; Sat–Sun 07:00–20:00": days with the same hours together.</summary>
    public static string Describe(Dictionary<string, List<string>> week)
    {
        static string Hours(List<string>? w) => w is { Count: > 0 } ? string.Join(", ", w.Select(x => x.Replace("-", "–"))) : "downtime all day";
        var parts = new List<string>();
        for (int d = 0; d < 7;)
        {
            var hours = Hours(week.GetValueOrDefault(Days[d]));
            int last = d;
            while (last + 1 < 7 && Hours(week.GetValueOrDefault(Days[last + 1])) == hours) last++;
            var name = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(Days[d]);
            if (last > d) name += "–" + CultureInfo.InvariantCulture.TextInfo.ToTitleCase(Days[last]);
            parts.Add($"{name} {hours}");
            d = last + 1;
        }
        if (parts.Count == 1) return parts[0] == "Mon–Sun downtime all day" ? "downtime all week" : "every day " + parts[0]["Mon–Sun ".Length..];
        return string.Join("; ", parts);
    }

    // ------------------------------------------------------------------ now

    /// <summary>
    /// Whether the PC is locked at <paramref name="now"/>, and until when: by the schedule or a parent's lock, unless an
    /// unlock runs. <paramref name="pcZone"/> is the fallback when the schedule's own time zone is not known here.
    /// </summary>
    public static DowntimeState Evaluate(DowntimeSettings? s, DateTimeOffset now, TimeZoneInfo pcZone, IEnumerable<DowntimeGrant>? localGrants = null)
    {
        if (s is not { Enabled: true }) return new DowntimeState();
        var zone = Zone(s, pcZone);
        var slots = Slots(s.Week);
        bool ScheduledAt(DateTimeOffset t) => !CanUse(slots, TimeZoneInfo.ConvertTime(t, zone).DateTime);
        bool ParentLockAt(DateTimeOffset t) => s.LockFrom <= t && !(s.LockUntil <= t);

        (DateTimeOffset Until, string By)? unlock = null;
        if (s.UnlockedUntil > now) unlock = (s.UnlockedUntil.Value, ByParent);
        foreach (var g in localGrants ?? [])
        {
            var until = s.GrantsRevokedAt is { } revoked && g.Created <= revoked && revoked < g.Until ? revoked : g.Until;
            if (until > now && (unlock is null || until > unlock.Value.Until)) unlock = (until, g.Source);
        }
        var u = unlock?.Until;
        bool LockedAt(DateTimeOffset t) => (ScheduledAt(t) || ParentLockAt(t)) && !(u > t);

        var scheduled = ScheduledAt(now);
        var locked = ParentLockAt(now);
        var state = new DowntimeState
        {
            Enabled = true,
            Scheduled = scheduled,
            Locked = locked,
            Active = (scheduled || locked) && unlock is null,
            UnlockedUntil = u,
            UnlockedBy = unlock?.By,
        };
        if (s.LockFrom is { } from && !(s.LockUntil <= now)) (state.LockFrom, state.LockUntil) = (from, s.LockUntil);
        var coming = state.LockComing;

        // Walk the schedule's quarter hours and the ends of the unlock and the lock, for the next changes.
        var extra = new[] { u, s.LockFrom, s.LockUntil }.Where(x => x > now).Select(x => x!.Value).Order().ToList();
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var intoSlot = TimeSpan.FromTicks(local.Minute % Step * TimeSpan.TicksPerMinute + local.Ticks % TimeSpan.TicksPerMinute);
        var t = now + (TimeSpan.FromMinutes(Step) - intoSlot);
        var end = now + Horizon;
        int e = 0;
        while (state.Next is null || scheduled && state.ScheduledEnd is null || coming && state.AvailableAgain is null)
        {
            DateTimeOffset at;
            if (e < extra.Count && extra[e] <= t) at = extra[e++];
            else { at = t; t += TimeSpan.FromMinutes(Step); }
            if (at > end) break;
            if (state.Next is null && LockedAt(at) != state.Active) state.Next = at;
            if (scheduled && state.ScheduledEnd is null && !ScheduledAt(at)) state.ScheduledEnd = at;
        // Unlocks end at the lock's start, so after it only the schedule and the lock count.
            if (coming && state.AvailableAgain is null && at > state.LockFrom && !ScheduledAt(at) && !ParentLockAt(at)) state.AvailableAgain = at;
        }
        return state;
    }

    /// <summary>
    /// When a lock that starts at <paramref name="from"/> ends: the end of the downtime then, or else the end of the next
    /// downtime. Null when there is no end within a week: the lock lasts until a parent ends it.
    /// </summary>
    public static DateTimeOffset? LockEnd(DowntimeSettings? s, DateTimeOffset from, TimeZoneInfo pcZone)
    {
        if (s is not { Enabled: true }) return null;
        var zone = Zone(s, pcZone);
        var slots = Slots(s.Week);
        bool ScheduledAt(DateTimeOffset t) => !CanUse(slots, TimeZoneInfo.ConvertTime(t, zone).DateTime);
        var local = TimeZoneInfo.ConvertTime(from, zone);
        var intoSlot = TimeSpan.FromTicks(local.Minute % Step * TimeSpan.TicksPerMinute + local.Ticks % TimeSpan.TicksPerMinute);
        bool downtimeSeen = ScheduledAt(from);
        for (var t = from + (TimeSpan.FromMinutes(Step) - intoSlot); t <= from + Horizon; t += TimeSpan.FromMinutes(Step))
        {
            if (ScheduledAt(t)) downtimeSeen = true;
            else if (downtimeSeen) return t;
        }
        return null;
    }

    /// <summary>
    /// A time on the schedule's clock for a sentence: "today at 9:00 PM", "tomorrow at 7:00 AM", "next Monday at 7:00 AM".
    /// </summary>
    public static string AtClock(DateTimeOffset t, int offsetMinutes, DateTimeOffset now, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var local = t.UtcDateTime.AddMinutes(offsetMinutes);
        var days = (local.Date - now.UtcDateTime.AddMinutes(offsetMinutes).Date).Days;
        var time = "at " + local.ToString("t", culture);
        return days switch
        {
            0 => "today " + time,
            1 => "tomorrow " + time,
            -1 => "yesterday " + time,
            > 1 and < 7 => "on " + local.ToString("dddd", culture) + " " + time,
            >= 7 => "next " + local.ToString("dddd", culture) + " " + time,
            _ => "on " + local.ToString("ddd d MMM", culture) + " " + time,
        };
    }

    /// <summary>"in 2 h 15 min", "in 5 min", "in less than a minute". Rounded down to the minute.</summary>
    public static string In(TimeSpan span)
    {
        var minutes = (int)Math.Round(span.TotalMinutes, MidpointRounding.AwayFromZero);
        if (minutes < 1) return "in less than a minute";
        if (minutes < 60) return $"in {minutes} min";
        var h = minutes / 60;
        var m = minutes % 60;
        if (h >= 48) return $"in {h / 24} days";
        return m == 0 ? $"in {h} h" : $"in {h} h {m} min";
    }
}
