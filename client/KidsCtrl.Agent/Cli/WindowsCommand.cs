using System.Runtime.Versioning;
using KidsCtrl.Agent.Core;
using KidsCtrl.Agent.Service;
using KidsCtrl.Client;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Cli;

/// <summary>
/// "kidsctrl-agent windows [--watch]": what screen time sees in this session, for testing. Prints the tray's view
/// (taskbar windows, the one in front, idle time, full screen) and the service's (the program and account behind each
/// window, the lock state, the display request, and whether the session counts as in use).
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsCommand
{
    public static int Run(bool watch)
    {
        uint session = Native.ProcessIdToSessionId(Environment.ProcessId, out var s) ? s : 0;
        do
        {
            var sample = TaskbarWindows.Sample();
            var locked = Native.SessionLocked(session);
            var display = Native.DisplayRequired();
            var usage = new SessionUsage
            {
                SessionId = session, Locked = locked, Sampled = true, IdleMs = sample.IdleMs, Fullscreen = sample.Fullscreen, DisplayRequired = display,
            };
            Util.Head($"{DateTime.Now:HH:mm:ss} session {session} ({Native.SessionUser(session) ?? "?"})");
            Util.Info($"locked: {locked}   idle: {TimeSpan.FromMilliseconds(sample.IdleMs):hh\\:mm\\:ss}   full screen: {sample.Fullscreen}   " +
                      $"display kept on (video): {display}   => {(UsageTracker.InUse(usage) ? "IN USE, time counts" : "not in use, nothing counts")}");
            Dictionary<string, int>? apps = null;
            foreach (var w in TaskbarWindows.List())
            {
                var facts = ProcessInspector.Get(w.Pid);
                // A minimized Store app: found by its AppUserModelID, as the service does.
                if (facts.ImagePath != null && UsageClock.IsFrameHost(facts.ImagePath) && w.Aumid != null &&
                    (apps ??= UsageClock.AppsByAumid(session)).TryGetValue(w.Aumid, out var appPid))
                    facts = ProcessInspector.Get(appPid);
                var program = facts.ImagePath is null ? "(process not readable)" : $"{UsageClock.Title(FileIdentity.Compute(facts.ImagePath).DisplayName, facts.ImagePath)}  {facts.ImagePath}";
                var line = $"{(w.Foreground ? "* " : "  ")}[{w.ClassName}] \"{Clip(w.Title, 50)}\"  pid {w.Pid} {facts.UserName}{(w.Aumid != null ? "  aumid " + w.Aumid : "")}\n      {program}";
                if (w.Foreground) Util.Ok(line); else Util.Info(line);
            }
            Util.Info("(* = in front: its program gets used time; every listed program gets open time)");
            if (watch) Thread.Sleep(UsageRules.SampleInterval);
        } while (watch);
        return 0;
    }

    static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
