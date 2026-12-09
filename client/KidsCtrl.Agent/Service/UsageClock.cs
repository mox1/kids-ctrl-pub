using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Counts screen time and program time every few seconds (<see cref="UsageTracker"/> does the arithmetic). Only what the
/// session alone can see comes from its tray: the taskbar windows, the one in front and the idle time. The service finds
/// out the rest itself, so a tray has no say over whose time it is. A process in another session than the tray's is
/// ignored. A child's session in downtime counts as locked.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UsageClock(UsageTracker tracker, Func<GuardPolicy?> policy, InventoryItems items, Action counted, ILogger log,
    Func<bool>? downtime = null, Action<IReadOnlyList<SessionUsage>, TimeSpan, Func<string?, bool>>? limits = null) : IDisposable
{
    readonly ConcurrentDictionary<uint, (long At, UsageSample Sample)> _samples = new();
    Timer? _timer;

    public void Start() => _timer = new Timer(_ => Tick(), null, UsageRules.SampleInterval, UsageRules.SampleInterval);

    /// <summary>See <see cref="UsageTracker.UnusedFor"/>.</summary>
    public TimeSpan UnusedFor => tracker.UnusedFor;

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>The pipe tells which session the tray runs in.</summary>
    public void Sampled(uint sessionId, UsageSample sample)
    {
        if (sample.Windows.Count > UsageRules.MaxWindows) sample.Windows = sample.Windows.Take(UsageRules.MaxWindows).ToList();
        _samples[sessionId] = (Environment.TickCount64, sample);
    }

    void Tick()
    {
        try
        {
            var current = policy();
            var sessions = new List<SessionUsage>();
            if (current != null)
            {
                bool display = Native.DisplayRequired();
                foreach (var id in Native.ActiveSessions()) sessions.Add(Describe(id, display, current.Matcher));
            }
            // Always counted, so that the "previous count" stays current. Without a policy nobody is in scope.
            Func<string?, bool> inScope = sid => current?.Matcher.AppliesToUser(sid) == true;
            var elapsed = tracker.Count(sessions, inScope);
            counted();
            limits?.Invoke(sessions, elapsed, inScope);
        }
        catch (Exception ex) { log.LogWarning("Counting screen time failed: {Error}", ex.Message); }
    }

    SessionUsage Describe(uint sessionId, bool displayRequired, ProgramMatcher matcher)
    {
        var fresh = _samples.TryGetValue(sessionId, out var s) && Environment.TickCount64 - s.At <= UsageRules.SampleFresh.TotalMilliseconds;
        var sid = Native.SessionUserSid(sessionId);
        return new SessionUsage
        {
            SessionId = sessionId,
            UserSid = sid,
            UserName = Native.SessionUser(sessionId),
            Locked = Native.SessionLocked(sessionId) || (downtime?.Invoke() == true && matcher.AppliesToUser(sid)),
            Sampled = fresh,
            IdleMs = fresh ? s.Sample.IdleMs : 0,
            Fullscreen = fresh && s.Sample.Fullscreen,
            DisplayRequired = displayRequired,
            Programs = fresh ? Programs(sessionId, s.Sample, matcher) : [],
        };
    }

    List<SessionProgram> Programs(uint sessionId, UsageSample sample, ProgramMatcher matcher)
    {
        var result = new List<SessionProgram>();
        Dictionary<string, int>? appsByAumid = null;
        foreach (var w in sample.Windows)
        {
            var facts = ProcessInspector.Get(w.Pid);
            if (facts.SessionId != sessionId || facts.ImagePath is null) continue;
            if (IsFrameHost(facts.ImagePath))
            {
                // A minimized Store app: its frame names the app, whose suspended process is in the same session.
                if (w.Aumid is null) continue;
                appsByAumid ??= AppsByAumid(sessionId);
                if (!appsByAumid.TryGetValue(w.Aumid, out var appPid)) continue;
                facts = ProcessInspector.Get(appPid);
                if (facts.ImagePath is null) continue;
            }
            if (matcher.IsOwn(facts.ImagePath)) continue;
                // agent.db has the program's name, from when the guard described it at its start.
            result.Add(new SessionProgram(facts.ImagePath, Title(items.Describe(facts.ImagePath, "launch")?.Title, facts.ImagePath), facts.UserSid, w.Foreground,
                facts.PackageFamilyName));
        }
        return result;
    }

    /// <summary>
    /// Some Store apps describe their exe as its file name ("Notepad.exe"). Without ".exe" it reads like the Start menu.
    /// Package display names do not work, because SYSTEM cannot load other users' package resource strings.
    /// </summary>
    internal static string Title(string? described, string path)
    {
        var t = string.IsNullOrWhiteSpace(described) ? WinPath.FileName(path) : described.Trim();
        return t.Length > 4 && t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t[..^4] : t;
    }

    internal static bool IsFrameHost(string path) => WinPath.FileName(path).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>By AppUserModelID.</summary>
    internal static Dictionary<string, int> AppsByAumid(uint sessionId)
    {
        var apps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    if (p.SessionId != sessionId) continue;
                    if (ProcessInspector.AppUserModelId(p.Id) is string aumid) apps.TryAdd(aumid, p.Id);
                }
                catch { /* exited */ }
            }
        return apps;
    }
}
