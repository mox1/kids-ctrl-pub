using System.Collections.Concurrent;
using System.Runtime.Versioning;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Keeps the tray running in every signed-in session. The service starts it as the session's user
/// (WTSQueryUserToken + CreateProcessAsUser), so it does not depend on the Run key and comes back when it closes:
///   - every few seconds, a session without a tray gets one;
///   - a tray that closes while its user is still signed in is started again and logged as a warning for the parents.
///     Signing out is not reported;
///   - a tray of another version (after an upgrade) is asked to close, ended if it does not, and replaced;
///   - a tray that keeps closing right after it starts is tried at most once a minute.
/// Trays it did not start are watched the same way, through the pipe.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrayKeeper(TrayBroker broker, string trayExe, ILogger log) : IDisposable
{
    sealed class Watched(SafeProcessHandle handle, int pid, string? userSid, string? userName, bool startedByUs)
    {
        public SafeProcessHandle Handle { get; } = handle;
        public int Pid { get; } = pid;
        public string? UserSid { get; } = userSid;
        public string? UserName { get; } = userName;
        public bool StartedByUs { get; } = startedByUs;
        public long StartedMs { get; } = Environment.TickCount64;
        /// <summary>Asked to close for an upgrade, so its exit is expected.</summary>
        public long ReplacingSinceMs;
    }

    /// <summary>Waiting to see whether its user signed out.</summary>
    sealed record Closed(uint SessionId, string? UserSid, string? UserName, uint ExitCode, long AtMs, bool Expected);

    static readonly TimeSpan Every = TimeSpan.FromSeconds(3);
    /// <summary>Running trays reconnect within a few seconds of the service starting, so wait for them first.</summary>
    static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(8);
    /// <summary>Signing out takes a few seconds.</summary>
    const long DecideAfterMs = 12_000;
    const long ReplaceGraceMs = 8_000;
    /// <summary>Closing this soon after a start counts toward the back-off.</summary>
    const long QuickFailMs = 30_000;
    const int QuickFailsBeforeBackoff = 3;
    const long BackoffMs = 60_000;
    /// <summary>Another copy already runs in the session (Program.cs). Not a close.</summary>
    public const uint ExitAlreadyRunning = 3;

    readonly ConcurrentDictionary<uint, Watched> _trays = new();
    readonly ConcurrentDictionary<uint, List<long>> _quickFails = new();
    readonly ConcurrentDictionary<uint, long> _nextTryMs = new();
    /// <summary>Per session. A session that is still starting up fails once or twice, which is no news.</summary>
    readonly ConcurrentDictionary<uint, int> _startFailures = new();
    readonly List<Closed> _closed = new();
    readonly long _startedMs = Environment.TickCount64;
    Timer? _timer;
    int _ticking;
    volatile bool _stopping;

    public void Start()
    {
        _timer = new Timer(_ => Tick(), null, Every, Every);
        broker.ClientsChanged += () => { if (!_stopping) ThreadPool.QueueUserWorkItem(_ => Tick()); };
    }

    public void Dispose()
    {
        _stopping = true;
        _timer?.Dispose();
        _timer = null;
        // The trays keep running and reconnect when the service is back.
        foreach (var w in _trays.Values) w.Handle.Dispose();
        _trays.Clear();
    }

    void Tick()
    {
        if (_stopping || Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try { TickCore(); }
        catch (Exception ex) { log.LogWarning("Keeping the trays running failed: {Error}", ex.Message); }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    void TickCore()
    {
        var now = Environment.TickCount64;
        var sessions = Native.SignedInSessions().ToHashSet();
        var connected = broker.Trays();
        var version = Util.Version;

        // Trays that connected by themselves: watch them too.
        foreach (var t in connected)
            if (t.Pid > 0 && !_trays.ContainsKey(t.SessionId)) Adopt(t);

        // Trays of another version: ask them to close, then end them.
        foreach (var t in connected.Where(t => t.Version != version))
            if (_trays.TryGetValue(t.SessionId, out var w) && w.Pid == t.Pid)
            {
                if (w.ReplacingSinceMs == 0)
                {
                    w.ReplacingSinceMs = now;
                    log.LogInformation("Replacing the tray {Old} in session {Session} with {New}", t.Version ?? "(older)", t.SessionId, version);
                    broker.SendExitToTray(t.Pid);
                }
                else if (now - w.ReplacingSinceMs > ReplaceGraceMs) Native.TerminateProcess(w.Handle, 0);
            }

        // Trays that closed.
        foreach (var (session, w) in _trays)
        {
            if (!Native.HasExited(w.Handle)) continue;
            if (!_trays.TryRemove(new(session, w))) continue;
            Native.GetExitCodeProcess(w.Handle, out var code);
            w.Handle.Dispose();
            bool expected = w.ReplacingSinceMs != 0 || code == ExitAlreadyRunning || !sessions.Contains(session);
            if (!expected && now - w.StartedMs < QuickFailMs)
            {
                var fails = _quickFails.GetOrAdd(session, _ => new());
                lock (fails) fails.Add(now);
            }
            lock (_closed) _closed.Add(new Closed(session, w.UserSid, w.UserName, code, now, expected));
            log.Log(expected ? LogLevel.Debug : LogLevel.Information, "The tray in session {Session} closed (exit code {Code})", session, code);
        }

        DecideClosed(now, sessions);

        // Every signed-in session gets a tray once its desktop (Explorer) is up, never one that is signing out. Wait a
        // moment at service start for running trays to reconnect.
        if (Environment.TickCount64 - _startedMs < StartGrace.TotalMilliseconds) return;
        HashSet<int>? shells = null;
        foreach (var session in sessions)
        {
            if (_trays.ContainsKey(session)) continue;
            shells ??= ShellSessions();
            if (!shells.Contains((int)session)) continue;
            if (connected.Any(t => t.SessionId == session && t.Version == version)) continue; // connected, but its process cannot be opened
            if (now < _nextTryMs.GetValueOrDefault(session)) continue;
            if (QuickFails(session, now) >= QuickFailsBeforeBackoff) _nextTryMs[session] = now + BackoffMs;
            StartTray(session);
        }
    }

    void Adopt(TrayClient t)
    {
        var h = Native.OpenProcess(Native.SYNCHRONIZE | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, t.Pid);
        if (h.IsInvalid) { h.Dispose(); return; }
        if (!_trays.TryAdd(t.SessionId, new Watched(h, t.Pid, t.UserSid, Native.SessionUser(t.SessionId), startedByUs: false))) h.Dispose();
    }

    void StartTray(uint session)
    {
        var user = Native.SessionUser(session);
        try
        {
            var (process, pid) = Native.StartInSession(session, trayExe, "");
            _trays[session] = new Watched(process, pid, Native.SessionUserSid(session), user, startedByUs: true);
            _startFailures.TryRemove(session, out _);
            log.LogInformation("Started the tray in session {Session} for {User} (process {Pid})", session, user, pid);
        }
        catch (Exception ex)
        {
            // For example right after sign-in, before the token is ready: the next tick tries again. Only lasting failures matter.
            _nextTryMs[session] = Environment.TickCount64 + 10_000;
            var failures = _startFailures.AddOrUpdate(session, 1, (_, n) => n + 1);
            log.Log(failures >= 3 ? LogLevel.Warning : LogLevel.Debug, "Could not start the tray in session {Session} for {User} ({Failures} tries): {Error}",
                session, user, failures, ex.Message);
        }
    }

    /// <summary>
    /// If the same user is still signed in to that session, the tray was ended or crashed, which the parents hear about.
    /// Otherwise the user signed out.
    /// </summary>
    void DecideClosed(long now, HashSet<uint> sessions)
    {
        List<Closed> due;
        lock (_closed)
        {
            due = _closed.Where(c => now - c.AtMs >= DecideAfterMs).ToList();
            _closed.RemoveAll(due.Contains);
        }
        foreach (var c in due)
        {
            if (c.Expected || !sessions.Contains(c.SessionId)) continue;
            var sid = Native.SessionUserSid(c.SessionId);
            if (sid is null || !string.Equals(sid, c.UserSid, StringComparison.OrdinalIgnoreCase)) continue;
            // TerminateProcess codes: Task Manager's End task uses 1, Stop-Process and taskkill /f use -1.
            var how = c.ExitCode switch
            {
                1 or 0xFFFFFFFF => "it was ended (in Task Manager, or by another program)",
                0 => "it closed",
                >= 0xC0000000 => $"it crashed (error 0x{c.ExitCode:X8})",
                _ => $"it stopped (exit code {c.ExitCode})",
            };
            var who = c.UserName ?? Native.SessionUser(c.SessionId) ?? "a user";
            log.LogWarning("The KidsCtrl tray closed in {User}'s session while they were signed in: {How}. KidsCtrl started it again.", who, how);
        }
    }

    /// <summary>Where Explorer runs.</summary>
    static HashSet<int> ShellSessions()
    {
        var result = new HashSet<int>();
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("explorer"))
            using (p) try { result.Add(p.SessionId); } catch { }
        return result;
    }

    int QuickFails(uint session, long now)
    {
        if (!_quickFails.TryGetValue(session, out var list)) return 0;
        lock (list)
        {
            list.RemoveAll(t => now - t > 5 * 60_000);
            return list.Count;
        }
    }
}
