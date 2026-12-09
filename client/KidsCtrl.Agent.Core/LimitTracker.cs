using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Core;

/// <summary>
/// Adds each child's time to the categories that cover what they use, per day on the limits' clock, in agent.db, and
/// says where each category stands. Extra time is the policy's plus what a parent gave on the PC with the password.
/// </summary>
public sealed class LimitTracker(AgentStore store, TimeProvider time)
{
    public TimeZoneInfo Zone(Policy? p) => LimitRules.Zone(p, time.LocalTimeZone);

    public string Today(Policy? p) => LimitRules.Today(time.GetUtcNow(), Zone(p));

    /// <summary>Time goes to each category that covers the app, once per category.</summary>
    public void CountPrograms(Policy? p, IEnumerable<(string UserSid, string Path, string? Package)> inFront, TimeSpan elapsed)
    {
        if (p?.Limits is not { Categories.Count: > 0 } limits || elapsed <= TimeSpan.Zero) return;
        var day = Today(p);
        foreach (var user in inFront.GroupBy(x => x.UserSid, StringComparer.OrdinalIgnoreCase))
        {
            var categories = user.SelectMany(x =>
            {
                var keys = LimitRules.AppKeys(x.Path, x.Package);
                return limits.Categories.Where(c => LimitRules.CoversApp(c, keys));
            }).Select(c => c.Id).ToList();
            if (categories.Count > 0) store.AddLimitUsage(day, user.Key, categories, (long)elapsed.TotalMilliseconds);
        }
    }

    /// <summary>Seconds per site since its last message.</summary>
    public void CountSites(Policy? p, string userSid, IEnumerable<(string Host, long Seconds)> sites)
    {
        if (p?.Limits is not { Categories.Count: > 0 } limits) return;
        var day = Today(p);
        foreach (var (host, seconds) in sites)
        {
            if (seconds <= 0) continue;
            var categories = LimitRules.CategoriesOfHost(limits.Categories, host).Select(c => c.Id).ToList();
            if (categories.Count > 0) store.AddLimitUsage(day, userSid, categories, seconds * 1000);
        }
    }

    /// <summary>Only categories with a limit today.</summary>
    public List<LimitState> States(Policy? p, string userSid, string? userName = null)
    {
        if (p?.Limits is not { Categories.Count: > 0 } limits) return [];
        var now = time.GetUtcNow();
        var zone = Zone(p);
        var day = LimitRules.Today(now, zone);
        var used = store.LimitUsage(day, userSid);
        var extra = limits.Extra.Where(e => e.Day == day && string.Equals(e.UserSid, userSid, StringComparison.OrdinalIgnoreCase))
            .Concat(store.LimitGrants(day, userSid)).ToList();
        var states = new List<LimitState>();
        foreach (var c in limits.Categories)
            if (LimitRules.State(c, now, zone, used.GetValueOrDefault(c.Id), extra.Where(e => e.CategoryId == c.Id).Sum(e => e.Minutes)) is { } s)
            {
                s.UserSid = userSid;
                s.UserName = userName;
                states.Add(s);
            }
        return states;
    }

    /// <summary>For the PC's status.</summary>
    public List<string> UsersToday(Policy? p) => p?.Limits is { Categories.Count: > 0 } ? store.LimitUsers(Today(p)) : [];
}
