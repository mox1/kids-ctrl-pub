using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Enforces time limits. After every count (screen time every 30 s, and each Firefox report) it works out where each
/// signed-in child's categories stand, and the trays warn. When a category's time runs out, its programs are asked to
/// close (WM_CLOSE, so a game can save), the child gets a limit card, and Firefox blocks its websites. After
/// <see cref="LimitRules.CloseGrace"/> the guard ends what still runs, and closes the category's programs as they start
/// until extra time comes or the day ends.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LimitClock(AgentEngine engine, Func<GuardPolicy?> policy, TrayBroker tray, Action<ProgramFacts, LimitAsk> showCard,
    Action<string> sweep, ILogger log)
{
    readonly object _lock = new();
    /// <summary>When the time ran out. The guard closes the programs once the grace has passed.</summary>
    readonly ConcurrentDictionary<(string User, string Category), DateTimeOffset> _reached = new(KeyComparer.Instance);
    /// <summary>What each child's trays were last told, so that a tray hears only changes.</summary>
    readonly Dictionary<string, string> _told = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>At the last count. The limit card names it when its category runs out.</summary>
    readonly ConcurrentDictionary<string, (string Path, string? Package, uint Session)> _inFront = new(StringComparer.OrdinalIgnoreCase);

    Policy? Policy => policy()?.Policy;

    /// <summary>The programs in front get their categories' time, then the limits are checked.</summary>
    public void Counted(IReadOnlyList<SessionUsage> sessions, TimeSpan elapsed, Func<string?, bool> inScope)
    {
        var inFront = sessions.Where(UsageTracker.InUse)
            .SelectMany(s => s.Programs.Where(p => p.Foreground && p.OwnerSid != null && inScope(p.OwnerSid)).Select(p => (p.OwnerSid!, p.Path, p.Package, s.SessionId)))
            .ToList();
        foreach (var (user, path, package, session) in inFront) _inFront[user] = (path, package, session);
        try { engine.Limits.CountPrograms(Policy, inFront.Select(x => (x.Item1, x.Path, x.Package)), elapsed); }
        catch (Exception ex) { log.LogWarning("Counting time limits failed: {Error}", ex.Message); }
        Check();
    }

    public void SitesCounted(string userSid, IEnumerable<(string Host, long Seconds)> sites)
    {
        try { engine.Limits.CountSites(Policy, userSid, sites); }
        catch (Exception ex) { log.LogWarning("Counting time limits for websites failed: {Error}", ex.Message); }
        Check();
    }

    /// <summary>
    /// Null when no used-up category closes this program. The guard asks at every child start and every sweep, so the usual
    /// answer must be quick.
    /// </summary>
    public LimitAsk? LimitFor(ProgramFacts facts)
    {
        if (_reached.IsEmpty || facts.UserSid is null || facts.ImagePath is null || Policy?.Limits is not { } limits) return null;
        var now = DateTimeOffset.UtcNow;
        HashSet<string>? keys = null;
        foreach (var ((user, category), at) in _reached)
        {
            if (!string.Equals(user, facts.UserSid, StringComparison.OrdinalIgnoreCase) || now - at < LimitRules.CloseGrace) continue;
            if (limits.Categories.FirstOrDefault(c => c.Id == category) is not { } c) continue;
            keys ??= LimitRules.AppKeys(facts.ImagePath, facts.PackageFamilyName);
            if (LimitRules.CoversApp(c, keys)) return new LimitAsk { CategoryId = c.Id, Name = c.Name };
        }
        return null;
    }

    /// <summary>For their trays and their Firefox.</summary>
    public List<LimitState> States(string? userSid)
    {
        if (userSid is null || policy() is not { } guard || !guard.Matcher.AppliesToUser(userSid)) return [];
        try { return engine.Limits.States(guard.Policy, userSid); }
        catch (Exception ex) { log.LogWarning("Reading time limits failed: {Error}", ex.Message); return []; }
    }

    /// <summary>
    /// After a count, a new policy or an answer: tells the trays what changed, and starts or lifts closing per category.
    /// </summary>
    public void Check()
    {
        if (policy() is not { } guard) return;
        var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in Native.ActiveSessions())
            if (Native.SessionUserSid(session) is { } sid && guard.Matcher.AppliesToUser(sid)) users.Add(sid);
        bool changed = false;
        var newlyReached = new List<(string User, LimitState State)>();
        lock (_lock)
        {
            var reachedNow = new HashSet<(string, string)>(KeyComparer.Instance);
            foreach (var user in users)
            {
                var states = States(user);
                foreach (var s in states.Where(s => s.Reached))
                {
                    reachedNow.Add((user, s.CategoryId));
                    if (_reached.TryAdd((user, s.CategoryId), DateTimeOffset.UtcNow)) { newlyReached.Add((user, s)); changed = true; }
                }
                // The trays hear a change of whole minutes left, or of what is used up.
                var told = string.Join(";", states.Select(s => $"{s.CategoryId}:{(s.LeftSeconds == long.MaxValue ? -1 : s.LeftSeconds / 60)}:{s.Reached}"));
                if (!_told.TryGetValue(user, out var before) || before != told)
                {
                    _told[user] = told;
                    tray.SendLimits(user, states);
                    engine.StatusChanged();
                }
            }
            // Extra time, a new day, or a changed or removed category: no longer closing. A child who signed out keeps theirs
            // until they are back, so signing in again is not a new "time limit reached".
            foreach (var key in _reached.Keys.Where(k => users.Contains(k.User) && !reachedNow.Contains(k)).ToList())
            {
                _reached.TryRemove(key, out _);
                changed = true;
                log.LogInformation("Time limit lifted for {Category} ({User})", key.Category, key.User);
            }
        }
        foreach (var (user, s) in newlyReached) Reached(user, s);
        if (changed) tray.BroadcastExtensionConfig();
    }

    /// <summary>Asks its programs to close, shows the card, and has the guard close what stays.</summary>
    void Reached(string userSid, LimitState s)
    {
        log.LogWarning("Time limit reached: {Category} for {User} ({Used} min used, limit {Limit} min + {Extra} min extra)",
            s.Name, userSid, s.UsedSeconds / 60, s.LimitMinutes, s.ExtraMinutes);
        engine.Enqueue(new AgentEvent
        {
            Type = EventTypes.Limit, UserSid = userSid, UserName = UserName(userSid),
            Message = $"Time limit reached for {s.Name} ({LimitRules.Minutes(s.LimitMinutes + s.ExtraMinutes)} today)",
        });
        if (Policy?.Limits?.Categories.FirstOrDefault(c => c.Id == s.CategoryId) is not { } category) return;
        var limit = new LimitAsk { CategoryId = category.Id, Name = category.Name };
        var running = Running(userSid, category);
        foreach (var session in running.GroupBy(r => r.SessionId))
            tray.CloseWindows(session.Key, session.Select(r => r.Pid).ToList());
        // The card names what the child had in front, else one of the category's running programs.
        var shown = _inFront.TryGetValue(userSid, out var front) && LimitRules.CoversApp(category, LimitRules.AppKeys(front.Path, front.Package))
            ? running.FirstOrDefault(r => string.Equals(r.ImagePath, front.Path, StringComparison.OrdinalIgnoreCase)) : null;
        if ((shown ?? running.FirstOrDefault()) is { } program) showCard(program, limit);
        if (running.Count > 0)
            _ = Task.Delay(LimitRules.CloseGrace + TimeSpan.FromSeconds(1)).ContinueWith(_ => sweep("time limit"));
    }

    static List<ProgramFacts> Running(string userSid, LimitCategory category)
    {
        var found = new List<ProgramFacts>();
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    if (p.SessionId == 0) continue;
                    var facts = ProcessInspector.Get(p.Id);
                    if (facts.ImagePath is null || !string.Equals(facts.UserSid, userSid, StringComparison.OrdinalIgnoreCase)) continue;
                    if (LimitRules.CoversApp(category, LimitRules.AppKeys(facts.ImagePath, facts.PackageFamilyName))) found.Add(facts);
                }
                catch { /* exited, or can't be opened */ }
            }
        return found;
    }

    static string? UserName(string userSid)
    {
        foreach (var session in Native.ActiveSessions())
            if (string.Equals(Native.SessionUserSid(session), userSid, StringComparison.OrdinalIgnoreCase)) return Native.SessionUser(session);
        return null;
    }

    sealed class KeyComparer : IEqualityComparer<(string User, string Category)>
    {
        public static readonly KeyComparer Instance = new();
        public bool Equals((string User, string Category) a, (string User, string Category) b) =>
            string.Equals(a.User, b.User, StringComparison.OrdinalIgnoreCase) && a.Category == b.Category;
        public int GetHashCode((string User, string Category) k) => HashCode.Combine(k.User.ToUpperInvariant(), k.Category);
    }
}
