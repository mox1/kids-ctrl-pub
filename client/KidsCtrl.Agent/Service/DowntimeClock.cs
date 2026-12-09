using System.Collections.Concurrent;
using System.Runtime.Versioning;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Enforces downtime (DESIGN.md §5). Every second it asks the engine whether downtime locks the PC and, while it does,
/// keeps the downtime screen up in every signed-in child session: "kidsctrl-tray.exe --downtime", started as the child,
/// which shows a desktop of its own (CreateDesktop/SwitchDesktop). It starts under Windows' lock screen too, so unlocking
/// leads straight to it.
///   - The screen reports every 2 s whether the session shows it. An unlocked session without it in front for 10 s gets a
///     new one. After 3 failed screens in 2 minutes the session is disconnected (Windows' sign-in screen), then retried.
///   - Meanwhile the guard closes the children's Task Manager, and screen time stops.
///   - The trays warn the child before downtime starts or an unlock ends.
/// When downtime ends, the screen is told to close, and is ended if it has not within 5 s.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DowntimeClock(AgentEngine engine, Func<GuardPolicy?> policy, TrayBroker tray, string screenExe, ILogger log, Action downtimeStarted) : IDisposable
{
    sealed class Screen(SafeProcessHandle process, int pid)
    {
        public SafeProcessHandle Process { get; } = process;
        public int Pid { get; } = pid;
        public long Started { get; } = Environment.TickCount64;
        public long LastOnTop;
        public long StopAsked;
        public bool ExitSent;
    }

    const long NotShownLimitMs = 10_000;
    /// <summary>A screen closes itself when downtime is over. If it has not by then, it is told.</summary>
    const long ExitAfterMs = 3_000;
    const long StopGraceMs = 8_000;
    const int FailuresBeforeFallback = 3;
    static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(2);
    static readonly TimeSpan ZoneCheckEvery = TimeSpan.FromSeconds(60);

    readonly ConcurrentDictionary<uint, Screen> _screens = new();
    readonly ConcurrentDictionary<uint, List<long>> _failures = new();
    readonly ConcurrentDictionary<uint, long> _lastFallback = new();
    DowntimeState? _last;
    volatile bool _active;
    Timer? _timer;
    int _ticking;
    string? _zoneId;
    long _zoneCheckedMs;

    /// <summary>For the children, right now.</summary>
    public bool Active => _active;

    public void Start() => _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        // Leave a downtime screen up: the restarted service takes it over, or ends it if downtime is over.
        foreach (var s in _screens.Values) s.Process.Dispose();
    }

    /// <summary>A new policy, an answer or a password unlock: look now.</summary>
    public void Changed() => ThreadPool.QueueUserWorkItem(_ => Tick(force: true));

    public void Shown(uint sessionId, bool onTop)
    {
        if (onTop && _screens.TryGetValue(sessionId, out var s)) s.LastOnTop = Environment.TickCount64;
    }

    /// <summary>As the server is told.</summary>
    public static ZoneInfo CurrentZone()
    {
        var z = TimeZoneInfo.Local;
        return new ZoneInfo { Id = z.Id, Iana = TimeZoneInfo.TryConvertWindowsIdToIanaId(z.Id, out var iana) ? iana : null, Name = z.DisplayName };
    }

    void Tick(bool force = false)
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            if (force) Task.Delay(200).ContinueWith(_ => Tick(force: true));
            return;
        }
        try { TickCore(force); }
        catch (Exception ex) { log.LogError("Downtime check failed (downtime may not lock or unlock the PC): {Error}", ex.Message); }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    void TickCore(bool force)
    {
        CheckTimeZone();
        var state = engine.Downtime();
        _active = state.Active;
        var last = _last;
        if (last is null || last.Enabled != state.Enabled || last.Active != state.Active || last.UnlockedUntil != state.UnlockedUntil
            || last.Next != state.Next || last.ScheduledEnd != state.ScheduledEnd || last.Locked != state.Locked
            || last.LockFrom != state.LockFrom || last.LockUntil != state.LockUntil || last.AvailableAgain != state.AvailableAgain)
        {
            _last = state;
            if (last != null && last.Active != state.Active)
            {
                var started = state.Locked && !state.Scheduled ? "Locked by a parent" : "Downtime started";
                if (state.Active) log.LogInformation("{Started}", started);
                else log.LogInformation("Downtime ended ({By})", state.UnlockedBy ?? "schedule");
                // Programs allowed "until downtime" stop being allowed now.
                if (state.Active && engine.Allows.DowntimeStarted(DateTimeOffset.UtcNow) is > 0 and var ended)
                    log.LogInformation("Downtime ended {Count} program allowance(s) given until downtime", ended);
                // The guard closes those programs and the children's Task Manager now, not at its next sweep.
                if (state.Active) downtimeStarted();
                engine.Enqueue(new AgentEvent
                {
                    Type = EventTypes.Downtime, Reason = state.Active ? DowntimeEvents.Started : DowntimeEvents.Ended,
                    Message = state.Active ? started : state.UnlockedBy switch
                    {
                        DowntimeRules.ByParent => "Downtime ended: unlocked by a parent",
                        DowntimeRules.ByPassword => "Downtime ended: unlocked with the password",
                        _ => "Downtime ended",
                    },
                });
            }
            engine.StatusChanged();
            force = true;
        }
        if (force) tray.BroadcastDowntime();

        var guard = policy();
        var active = Native.ActiveSessions();
        var children = active.Where(id => guard?.Matcher.AppliesToUser(Native.SessionUserSid(id)) == true).ToHashSet();
        if (state.Active)
            foreach (var id in children) KeepScreen(id);

        // Screens no longer needed: downtime ended, or the session is not a child's. A screen in a disconnected session
        // stays, because the child comes back to it.
        foreach (var (id, screen) in _screens)
        {
            if (Native.HasExited(screen.Process))
            {
                if (_screens.TryRemove(new(id, screen))) screen.Process.Dispose();
                continue;
            }
            bool needed = state.Active && (children.Contains(id) || !active.Contains(id));
            if (needed) { screen.StopAsked = 0; screen.ExitSent = false; continue; }
            var now = Environment.TickCount64;
            if (screen.StopAsked == 0) screen.StopAsked = now;
            else if (!screen.ExitSent && now - screen.StopAsked > ExitAfterMs)
            {
                screen.ExitSent = true;
                tray.SendExit(id);
            }
            else if (now - screen.StopAsked > StopGraceMs)
            {
                log.LogInformation("The downtime screen in session {Session} didn't close: ending it", id);
                Native.TerminateProcess(screen.Process, 0);
            }
        }
    }

    void KeepScreen(uint id)
    {
        var now = Environment.TickCount64;
        if (_screens.TryGetValue(id, out var s))
        {
            if (Native.HasExited(s.Process))
            {
                _screens.TryRemove(new(id, s));
                s.Process.Dispose();
                log.LogWarning("The downtime screen in session {Session} closed during downtime", id);
                Failed(id);
            }
            else if (!Native.SessionLocked(id) && now - Math.Max(s.Started, s.LastOnTop) > NotShownLimitMs)
            {
                log.LogWarning("The downtime screen in session {Session} hasn't been in front for {Seconds} s: starting a new one", id, NotShownLimitMs / 1000);
                Native.TerminateProcess(s.Process, 0);
                _screens.TryRemove(new(id, s));
                s.Process.Dispose();
                Failed(id);
            }
            else return;
        }

        if (RecentFailures(id) >= FailuresBeforeFallback)
        {
            // The screen keeps failing: fall back to Windows' own sign-in screen, at most once a minute.
            if (!Native.SessionLocked(id) && now - _lastFallback.GetValueOrDefault(id, long.MinValue / 2) > 60_000)
            {
                _lastFallback[id] = now;
                var ok = Native.DisconnectSession(id);
                log.LogWarning("The downtime screen keeps failing in session {Session}: {What}", id, ok ? "showed Windows' sign-in screen instead" : "disconnecting failed too");
                engine.Enqueue(new AgentEvent
                {
                    Type = EventTypes.Downtime, Reason = DowntimeEvents.ScreenFailed, UserSid = Native.SessionUserSid(id), UserName = Native.SessionUser(id),
                    Message = "The downtime screen kept failing, so KidsCtrl switched to the Windows sign-in screen.",
                });
            }
            return;
        }

        try
        {
            var (process, pid) = Native.StartInSession(id, screenExe, "--downtime");
            _screens[id] = new Screen(process, pid);
            log.LogInformation("Downtime screen started in session {Session} (process {Pid})", id, pid);
        }
        catch (Exception ex)
        {
            log.LogWarning("Could not start the downtime screen in session {Session}: {Error}", id, ex.Message);
            Failed(id);
        }
    }

    void Failed(uint id)
    {
        var list = _failures.GetOrAdd(id, _ => new List<long>());
        lock (list) list.Add(Environment.TickCount64);
    }

    int RecentFailures(uint id)
    {
        if (!_failures.TryGetValue(id, out var list)) return 0;
        lock (list)
        {
            list.RemoveAll(t => Environment.TickCount64 - t > FailureWindow.TotalMilliseconds);
            return list.Count;
        }
    }

    /// <summary>
    /// Checked once a minute. A standard user can change it. Downtime keeps following the schedule's own time zone, and the
    /// parents hear about the change.
    /// </summary>
    void CheckTimeZone()
    {
        var now = Environment.TickCount64;
        if (_zoneId != null && now - Interlocked.Read(ref _zoneCheckedMs) < ZoneCheckEvery.TotalMilliseconds) return;
        Interlocked.Exchange(ref _zoneCheckedMs, now);
        TimeZoneInfo.ClearCachedData();
        var zone = TimeZoneInfo.Local;
        var before = _zoneId;
        _zoneId = zone.Id;
        if (before is null || before == zone.Id) return;
        log.LogInformation("Windows' time zone changed from {Before} to {After}", before, zone.Id);
        engine.StatusChanged();
        if (engine.Policy?.Downtime is { Enabled: true } d)
            engine.Enqueue(new AgentEvent
            {
                Type = EventTypes.Downtime, Reason = DowntimeEvents.TimeZoneChanged,
                Message = $"Windows' time zone was changed from {before} to {zone.Id}. Downtime keeps following {d.TimeZoneName ?? d.TimeZone ?? d.TimeZoneIana ?? "the schedule's time zone"}.",
            });
    }
}
