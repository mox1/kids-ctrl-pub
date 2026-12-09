using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Core;

/// <summary>
/// The service's current or last run, in agent.db: written at start, every minute, and at an orderly end. The next start
/// tells a Windows shutdown from a stopped service, and from a process ended without a stop (End task, taskkill, a
/// crash), which never says goodbye.
/// </summary>
public sealed class ServiceRun
{
    public const string MetaKey = "service_run";

    /// <summary>An end that left this behind was not orderly.</summary>
    public const string Running = "running";
    /// <summary>The Service Control Manager stopped it while Windows kept running: someone stopped the service.</summary>
    public const string Stopped = "stopped";
    /// <summary>Windows shut down or restarted.</summary>
    public const string Shutdown = "shutdown";
    /// <summary>KidsCtrl's own installer stopped it to put a new version in place.</summary>
    public const string Update = "update";
    public const string Uninstall = "uninstall";

    public string State { get; set; } = Running;
    public DateTimeOffset Started { get; set; }
    /// <summary>Written every minute: about when the service was last alive.</summary>
    public DateTimeOffset Alive { get; set; }
    /// <summary>For an orderly end.</summary>
    public DateTimeOffset? Ended { get; set; }
    /// <summary>The same value at the next start means that Windows kept running in between.</summary>
    public DateTimeOffset Boot { get; set; }
    public string? Version { get; set; }

    public static ServiceRun? Read(AgentStore store)
    {
        try { return store.GetMeta(MetaKey) is { } json ? KcJson.Deserialize<ServiceRun>(json) : null; }
        catch (Exception) { return null; }   // unreadable: as if there were none
    }

    public void Write(AgentStore store) => store.SetMeta(MetaKey, KcJson.Serialize(this));
}

/// <summary>The service's start arguments from the watchdog task.</summary>
/// <param name="StartType">As the watchdog found it: Automatic, Manual, Disabled, or Deleted.</param>
public sealed record WatchdogStart(string StartType)
{
    public const string Marker = "watchdog";
    public const string Automatic = "Automatic", Deleted = "Deleted";

    public string[] ToArgs() => [Marker, StartType];

    /// <summary>Null when Windows, or someone at the PC, started it.</summary>
    public static WatchdogStart? FromArgs(IReadOnlyList<string>? args) =>
        args is { Count: >= 1 } && args[0] == Marker ? new(args.Count > 1 && args[1].Length is > 0 and <= 20 ? args[1] : Automatic) : null;
}

/// <summary>A line about the service's own life for the debugging log.</summary>
public sealed record RunNote(string Level, string Message);

public static class ServiceRuns
{
    /// <summary>Boot times closer than this are the same boot.</summary>
    static readonly TimeSpan SameBoot = TimeSpan.FromMinutes(2);

    /// <summary>
    /// What the parents hear at start about the time since the last run. Nothing after a shutdown, an update, or a first
    /// start. A warning when the service was off while Windows ran: stopped, ended, or kept from starting until the
    /// watchdog restored it. A power loss is only information.
    /// </summary>
    /// <param name="last">Null on a first start.</param>
    /// <param name="watchdog">Set when the watchdog task started the service.</param>
    public static RunNote? AtStart(ServiceRun? last, DateTimeOffset now, DateTimeOffset boot, WatchdogStart? watchdog, Func<DateTimeOffset, string>? clock = null)
    {
        clock ??= t => t.ToLocalTime().ToString("HH:mm");
        bool sameBoot = last != null && (boot - last.Boot).Duration() < SameBoot;
        var by = watchdog != null ? "The watchdog restarted it" : "It is running again";
        // What kept it from starting, as the watchdog found it.
        var kept = watchdog?.StartType switch
        {
            null or WatchdogStart.Automatic => null,
            WatchdogStart.Deleted => "The service had been deleted (not by uninstalling KidsCtrl). The watchdog reinstalled it.",
            var type => $"The service had been set not to start ({type}). The watchdog set it back to Automatic.",
        };
        string With(string text) => kept is null ? text : text + " " + kept;

        if (last is null)
            // No record: a first start, or a service that the watchdog restored before this version ever ran.
            return kept is null ? null : new(LogLevels.Warn, With("The KidsCtrl service was not running on this PC. " + by + "."));

        switch (last.State)
        {
            case ServiceRun.Running when sameBoot:
                return new(LogLevels.Warn, With($"The KidsCtrl service was ended (in Task Manager, for example) or crashed at about {clock(last.Alive)}. " +
                    $"It was off for {Span(now - last.Alive)}. {by}."));
            case ServiceRun.Running:
                // Windows started since: the PC went down without telling its services.
                return watchdog != null
                    ? new(LogLevels.Warn, With($"The KidsCtrl service did not start with Windows; it was off for {Span(now - boot)}. {by}."))
                    : new(LogLevels.Info, $"This PC lost power or crashed at about {clock(last.Alive)}.");
            case ServiceRun.Stopped:
                return new(LogLevels.Warn, With($"The KidsCtrl service had been stopped at {clock(last.Ended ?? last.Alive)} and stayed off for {Span(now - (last.Ended ?? last.Alive))}. {by}."));
            default:
                // After a shutdown, an update or an uninstall, the service starts by itself. If the watchdog had to start it,
                // something kept it off while Windows ran.
                if (watchdog is null) return null;
                var since = sameBoot ? last.Ended ?? last.Alive : boot;
                return new(LogLevels.Warn, With(sameBoot
                    ? $"The KidsCtrl service was not running; it was off for {Span(now - since)}. {by}."
                    : $"The KidsCtrl service did not start with Windows; it was off for {Span(now - since)}. {by}."));
        }
    }

    /// <summary>For the debugging log and the "stopped" event. Null: nothing worth a line.</summary>
    public static RunNote? AtStop(string state) => state switch
    {
        ServiceRun.Stopped => new(LogLevels.Warn, "Someone with administrator rights stopped the KidsCtrl service. " +
                                                  "The watchdog restarts it within 15 minutes."),
        ServiceRun.Update => new(LogLevels.Info, "The KidsCtrl service stops for an update."),
        _ => null,
    };

    /// <summary>"12 minutes", "1 hour 5 minutes", "less than a minute".</summary>
    public static string Span(TimeSpan t)
    {
        if (t < TimeSpan.FromMinutes(1)) return "less than a minute";
        static string N(long n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")}";
        if (t < TimeSpan.FromHours(1)) return N((long)t.TotalMinutes, "minute");
        if (t < TimeSpan.FromDays(1)) return t.Minutes == 0 ? N((long)t.TotalHours, "hour") : $"{N((long)t.TotalHours, "hour")} {N(t.Minutes, "minute")}";
        return t.Hours == 0 ? N((long)t.TotalDays, "day") : $"{N((long)t.TotalDays, "day")} {N(t.Hours, "hour")}";
    }
}
