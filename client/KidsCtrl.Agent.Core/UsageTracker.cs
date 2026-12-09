using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Core;

/// <summary>A signed-in session at one count.</summary>
public sealed class SessionUsage
{
    public uint SessionId { get; init; }
    /// <summary>Screen time is theirs.</summary>
    public string? UserSid { get; init; }
    public string? UserName { get; init; }
    public bool Locked { get; init; }
    /// <summary>The tray sent a fresh sample. Without one there is no idle time and no program detail.</summary>
    public bool Sampled { get; init; }
    public long IdleMs { get; init; }
    public bool Fullscreen { get; init; }
    /// <summary>A video is playing.</summary>
    public bool DisplayRequired { get; init; }
    /// <summary>Programs with a taskbar window, looked up by the service from the sample.</summary>
    public IReadOnlyList<SessionProgram> Programs { get; init; } = [];
}

/// <param name="OwnerSid">The account it runs as, whose time it is. Usually the session's user.</param>
/// <param name="Foreground">Its window, or a dialog it owns, is in front.</param>
/// <param name="Package">Time limits know Store apps by it.</param>
public sealed record SessionProgram(string Path, string? Title, string? OwnerSid, bool Foreground, string? Package = null);

/// <summary>
/// Turns the service's samples into screen time and program time in agent.db, per hour of the PC's local time. A session
/// counts while it is unlocked and in use: keyboard or mouse in the last <see cref="UsageRules.IdleAfter"/>, or a video or
/// full-screen program. Then, for the time since the last count:
///   - its user gets screen time, if the rules apply to them;
///   - every program with a taskbar window gets open time, and the one in front used time, for the account that runs it.
///     A program with several windows counts once.
/// A session without a recent tray sample still gets screen time, marked untracked, so closing the tray does not hide
/// time. Nothing counts across a gap longer than <see cref="UsageRules.MaxGap"/>.
/// </summary>
public sealed class UsageTracker(AgentStore store, TimeProvider time)
{
    readonly object _lock = new();
    long? _last;
    long _lastUsed = time.GetTimestamp();

    public static bool InUse(SessionUsage s) =>
        !s.Locked && (!s.Sampled || s.IdleMs < UsageRules.IdleAfter.TotalMilliseconds || s.DisplayRequired || s.Fullscreen);

    /// <summary>
    /// How long no session was in use. Add <see cref="UsageRules.IdleAfter"/> for the time without input. Counted from the
    /// start, and again from the end of a gap.
    /// </summary>
    public TimeSpan UnusedFor { get { lock (_lock) return time.GetElapsedTime(_lastUsed); } }

    /// <summary>Returns the time counted: zero for the first call, or after a gap.</summary>
    public TimeSpan Count(IReadOnlyList<SessionUsage> sessions, Func<string?, bool> inScope)
    {
        lock (_lock)
        {
            var now = time.GetTimestamp();
            var elapsed = _last is long last ? time.GetElapsedTime(last, now) : TimeSpan.Zero;
            _last = now;
            if (elapsed > UsageRules.MaxGap || sessions.Any(InUse)) _lastUsed = now;
            if (elapsed <= TimeSpan.Zero || elapsed > UsageRules.MaxGap) return TimeSpan.Zero;

            var ms = (long)Math.Round(elapsed.TotalMilliseconds);
            var local = TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone);
            var day = UsageRules.Day(local.DateTime);
            var hour = local.Hour;

            var screen = new List<AgentStore.ScreenUsage>();
            var programs = new Dictionary<(string Owner, string Path), (string? Title, bool Foreground)>(ProgramKey.Comparer);
            foreach (var s in sessions.Where(InUse))
            {
                if (s.UserSid != null && inScope(s.UserSid))
                    screen.Add(new(day, hour, s.UserSid, s.UserName, ms, s.Sampled ? 0 : ms));
                foreach (var p in s.Programs)
                {
                    if (p.OwnerSid is null || !inScope(p.OwnerSid)) continue;
                    var key = (p.OwnerSid, p.Path);
                    programs[key] = programs.TryGetValue(key, out var seen) ? (seen.Title ?? p.Title, seen.Foreground || p.Foreground) : (p.Title, p.Foreground);
                }
            }
            store.AddUsage(screen, programs.Select(kv =>
                new AgentStore.ProgramUsage(day, hour, kv.Key.Owner, kv.Key.Path, kv.Value.Title, kv.Value.Foreground ? ms : 0, ms)).ToList());
            return elapsed;
        }
    }

    /// <summary>Case-insensitive, like Windows.</summary>
    sealed class ProgramKey : IEqualityComparer<(string Owner, string Path)>
    {
        public static readonly ProgramKey Comparer = new();
        public bool Equals((string Owner, string Path) a, (string Owner, string Path) b) =>
            string.Equals(a.Owner, b.Owner, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Owner, string Path) k) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Owner), StringComparer.OrdinalIgnoreCase.GetHashCode(k.Path));
    }
}
