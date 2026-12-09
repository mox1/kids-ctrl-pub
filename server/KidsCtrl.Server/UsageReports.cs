using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// Screen-time reports from the PCs' hourly totals. Days are the PC's local dates, asked for by the parent's local date
/// (the same for a family in one time zone). A program's rows are grouped by name, so an app that moves to a new folder
/// with every update (Discord's app-1.0.9xxx) stays one line.
/// </summary>
public sealed class UsageReports(Store store)
{
    public const int MaxDays = 92;

    public static DateOnly ParseDay(string? s, string name) =>
        UsageRules.TryParseDay(s, out var d) ? d : throw AdminException.BadRequest($"{name} must be a date like 2026-09-29.");

    static string Day(DateOnly d) => d.ToString(UsageRules.DayFormat, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Every child account on every PC, and any other account with screen time in the last 30 days.</summary>
    public List<UsagePersonView> Overview(DateOnly today)
    {
        var weekStart = Day(today.AddDays(-6));
        var todayText = Day(today);
        var recent = store.UsageAccounts(Day(today.AddDays(-30))).ToLookup(a => a.DeviceId);
        var people = new List<UsagePersonView>();
        foreach (var dev in store.ListDevices())
        {
            var users = store.GetUsers(dev.Id).ToDictionary(u => u.Sid, StringComparer.OrdinalIgnoreCase);
            var sids = users.Values.Where(u => u.IsChild).Select(u => u.Sid)
                .Concat(recent[dev.Id].Select(a => a.UserSid)).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var sid in sids)
            {
                var week = store.ScreenUsage(dev.Id, sid, weekStart, todayText);
                var programsToday = GroupPrograms(dev.Id, store.ProgramUsage(dev.Id, sid, todayText, todayText), [today]);
                var top = programsToday.FirstOrDefault(p => p.Used > 0);
                var account = recent[dev.Id].FirstOrDefault(a => a.UserSid.Equals(sid, StringComparison.OrdinalIgnoreCase));
                people.Add(new UsagePersonView(dev.Id, dev.Name, sid, NameOf(sid, users, account?.UserName ?? week.LastOrDefault()?.UserName),
                    users.TryGetValue(sid, out var u) && u.IsChild,
                    Today: week.Where(r => r.Day == todayText).Sum(r => r.Active),
                    Week: week.Sum(r => r.Active),
                    TopProgram: top?.Title, TopProgramUsed: top?.Used ?? 0,
                    LastDay: account?.LastDay));
            }
        }
        return people.OrderBy(p => p.UserName, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Inclusive range. No account: the busiest child.</summary>
    public UsageReportView Report(DeviceRow dev, string? userSid, DateOnly from, DateOnly to)
    {
        if (to < from) throw AdminException.BadRequest("from must not be after to.");
        if (to.DayNumber - from.DayNumber + 1 > MaxDays) throw AdminException.BadRequest($"A report covers at most {MaxDays} days.");
        string fromText = Day(from), toText = Day(to);
        var users = store.GetUsers(dev.Id).ToDictionary(u => u.Sid, StringComparer.OrdinalIgnoreCase);
        var sid = userSid is { Length: > 0 } ? userSid : PickAccount(dev.Id, users, fromText, toText);
        var days = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays).ToList();
        if (sid is null)
            return new UsageReportView(dev.Id, dev.Name, null, null, fromText, toText, 0, 0,
                days.Select(d => new UsageDayView(Day(d), 0, 0, new long[24])).ToList(), new long[24], [], null);

        var screen = store.ScreenUsage(dev.Id, sid, fromText, toText);
        var programRows = store.ProgramUsage(dev.Id, sid, fromText, toText);
        var byDay = screen.GroupBy(r => r.Day).ToDictionary(g => g.Key, g => (Active: g.Sum(r => r.Active), Untracked: g.Sum(r => r.Untracked)));
        var hours = new long[24];
        var dayHours = new Dictionary<string, long[]>();
        foreach (var r in screen)
        {
            hours[r.Hour] += r.Active;
            (dayHours.TryGetValue(r.Day, out var h) ? h : dayHours[r.Day] = new long[24])[r.Hour] += r.Active;
        }
        return new UsageReportView(dev.Id, dev.Name, sid, NameOf(sid, users, screen.LastOrDefault(r => r.UserName != null)?.UserName),
            fromText, toText,
            Screen: screen.Sum(r => r.Active), Untracked: screen.Sum(r => r.Untracked),
            Days: days.Select(d => byDay.TryGetValue(Day(d), out var t) ? new UsageDayView(Day(d), t.Active, t.Untracked, dayHours[Day(d)]) : new UsageDayView(Day(d), 0, 0, new long[24])).ToList(),
            Hours: hours,
            Programs: GroupPrograms(dev.Id, programRows, days),
            Updated: store.UsageUpdated(dev.Id, sid),
            Categories: ProgramCategories(dev, programRows));
    }

    /// <summary>
    /// Each category's programs: time in use and open, summed the way the PC counts a limit. Null when the PC has no categories.
    /// </summary>
    List<CategoryUsageView>? ProgramCategories(DeviceRow dev, List<ProgramTimeRow> rows)
    {
        if (dev.Limits is not { Categories.Count: > 0 } limits) return null;
        // A Store app is known by its package, any other program by its install folder.
        var keys = rows.Select(r => r.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(p => p,
            p => LimitRules.AppKeys(p, store.GetInventoryItem(dev.Id, p)?.Item.PackageFamilyName), StringComparer.OrdinalIgnoreCase);
        return limits.Categories.Select(c =>
        {
            var mine = rows.Where(r => LimitRules.CoversApp(c, keys[r.Path])).ToList();
            return new CategoryUsageView(c.Id, c.Name, mine.Sum(r => r.Used), mine.Sum(r => r.Open), 0,
                mine.Where(r => r.Used + r.Open > 0).Select(r => r.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }).ToList();
    }

    /// <summary>The child with the most screen time, else the first child, else anyone with screen time.</summary>
    string? PickAccount(string deviceId, Dictionary<string, UserRow> users, string from, string to)
    {
        var withUsage = store.UsageAccounts(from).Where(a => a.DeviceId == deviceId)
            .Select(a => (a.UserSid, Total: store.ScreenUsage(deviceId, a.UserSid, from, to).Sum(r => r.Active)))
            .Where(a => a.Total > 0).OrderByDescending(a => a.Total).ToList();
        bool IsChild(string sid) => users.TryGetValue(sid, out var u) && u.IsChild;
        return withUsage.Where(a => IsChild(a.UserSid)).Select(a => a.UserSid).FirstOrDefault()
               ?? users.Values.Where(u => u.IsChild).Select(u => u.Sid).FirstOrDefault()
               ?? withUsage.Select(a => a.UserSid).FirstOrDefault();
    }

    static string NameOf(string sid, Dictionary<string, UserRow> users, string? reported) =>
        users.TryGetValue(sid, out var u) ? u.Name : reported is { Length: > 0 } ? reported : sid;

    List<UsageProgramView> GroupPrograms(string deviceId, List<ProgramTimeRow> rows, List<DateOnly> days)
    {
        var dayIndex = days.Select((d, i) => (Day(d), i)).ToDictionary(x => x.Item1, x => x.i);
        // Each file uses the newest name it was reported with, so a renamed program stays one line.
        var nameOf = rows.GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key,
            g => (g.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.Title))?.Title ?? WinPath.FileName(g.Key)).Trim(), StringComparer.OrdinalIgnoreCase);
        return rows.GroupBy(r => nameOf[r.Path], StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var perDay = new long[days.Count];
                var perHour = new long[24];
                foreach (var r in g)
                {
                    if (dayIndex.TryGetValue(r.Day, out var i)) perDay[i] += r.Used;
                    perHour[r.Hour] += r.Used;
                }
                var paths = g.GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase).OrderByDescending(p => p.Sum(r => r.Used + r.Open)).Select(p => p.Key).ToList();
                var item = store.GetInventoryItem(deviceId, paths[0])?.Item;
                return new UsageProgramView(g.Key, paths, item?.ToFileFacts().Signer?.DisplayName ?? item?.CompanyName,
                    g.Sum(r => r.Used), g.Sum(r => r.Open), perDay, perHour);
            })
            .OrderByDescending(p => p.Used).ThenByDescending(p => p.Open).ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
            .Take(100).ToList();
    }
}
