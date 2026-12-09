using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Core;

/// <summary>
/// Keeps repeated events from flooding the parent's Activity list. A program the child keeps starting, or one with many
/// processes (browsers, Electron apps), gives one event per window instead of one per process:
///   - audit mode's would-block: once a day per program and user
///   - a real block: once per 30 seconds per program and user
/// The first event in a window is sent at once. Repeats are counted in agent.db and sent as one follow-up event when the
/// window closes.
/// </summary>
public sealed class EventFolder(AgentStore store, TimeProvider time)
{
    public static readonly TimeSpan WouldBlockWindow = TimeSpan.FromDays(1);
    public static readonly TimeSpan BlockWindow = TimeSpan.FromSeconds(30);

    readonly object _lock = new();

    static TimeSpan? WindowFor(string type) => type switch
    {
        EventTypes.WouldBlock => WouldBlockWindow,
        EventTypes.Block => BlockWindow,
        _ => null,
    };

    /// <summary>
    /// None when it only repeats an open window. Otherwise the event, after the unsent follow-up of a closed window.
    /// </summary>
    public List<AgentEvent> Admit(AgentEvent e)
    {
        if (WindowFor(e.Type) is not TimeSpan window) return [e];
        lock (_lock)
        {
            var key = Key(e);
            var now = time.GetUtcNow();
            var fold = store.GetFold(key);
            if (fold != null && fold.WindowEnd > now)
            {
                store.CountInFold(key);
                return [];
            }
            var send = new List<AgentEvent>();
            if (fold is { Count: > 1 }) send.Add(FollowUp(fold));
            store.StartFold(key, now + window, e);
            send.Add(e);
            return send;
        }
    }

    /// <summary>For windows that closed with repeats in them.</summary>
    public List<AgentEvent> TakeClosed()
    {
        lock (_lock)
            return store.TakeClosedFolds(time.GetUtcNow()).Where(f => f.Count > 1).Select(FollowUp).ToList();
    }

    static AgentEvent FollowUp(AgentStore.EventFold fold)
    {
        var e = fold.First; // a fresh copy, read back from the database
        e.Id = Guid.NewGuid().ToString("N");
        e.Time = fold.WindowEnd;
        e.Count = fold.Count - 1;
        e.Message = $"{e.Count} more time{(e.Count == 1 ? "" : "s")} since the event before";
        return e;
    }

    static string Key(AgentEvent e) => $"{e.Type}|{e.Path?.ToLowerInvariant()}|{e.UserSid}";
}
