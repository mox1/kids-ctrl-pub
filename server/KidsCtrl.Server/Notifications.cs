using System.Text.Json;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>Quick: done in one click (on the page or a browser notification). Otherwise the page opens a dialog.</summary>
public sealed record NotificationAction(string Id, string Label, bool Quick, bool Primary = false, bool Danger = false);

/// <summary>A PC's tab, or the notifications list.</summary>
public sealed record NotificationTarget(string View, string? DeviceId = null, string? Tab = null);

/// <summary>For the parent who asks.</summary>
public sealed record NotificationView(
    string Id, string? DeviceId, string? DeviceName, string Kind, string Title, string? Body, DateTimeOffset Created, DateTimeOffset Updated,
    bool ActionRequired, bool Open, DateTimeOffset? ResolvedAt, string? Resolution, bool Read, DateTimeOffset? ReadAt, string? ReadVia,
    DateTimeOffset? DeliveredAt, string? DeliveredVia, List<NotificationAction> Actions, NotificationTarget Target, RequestView? Request);

/// <summary>Unread (for this parent), waiting for an answer (anyone's), and the newest unread ones.</summary>
public sealed record NotificationSummaryView(int Unread, int Open, List<NotificationView> Latest);

public sealed record ActionOutcome(bool Ok, string Message);

/// <summary>The result of a push to one browser. Send a test notification shows them.</summary>
public sealed record PushOutcome(long Id, string Service, bool Ok, bool Removed, string? Error);

/// <summary>
/// The parents' notifications: one per thing that needs them, kept on the server. Most wait for an answer (a child's
/// request, new programs, a PC on the wrong time zone) and stay open until it comes from any channel. The rest are news.
/// Channels: the parent page, a browser notification while a KidsCtrl tab is open, and Web Push. Delivery and reading are
/// recorded per parent. See DESIGN.md, "Notifications".
/// </summary>
public sealed class Notifications(Store store, PolicyService policy, WebPush push, ServerOptions options, ILogger<Notifications> log)
{
    DateTimeOffset Now => options.Time.GetUtcNow();

    /// <summary>Unread alerts of one kind on one PC within this time update one notification instead of piling up.</summary>
    static readonly TimeSpan AlertFold = TimeSpan.FromHours(1);

    // ------------------------------------------------------------------ what creates them

    /// <summary>It waits for the parent's answer.</summary>
    public void RequestCreated(DeviceRow dev, RequestRow req)
    {
        var r = req.Request;
        var who = r.UserName is { } u ? ShortUser(u) : "Your child";
        string title, body;
        if (r.IsUnlock)
        {
            title = $"{who} asks to use {dev.Name}";
            body = "During downtime" + (r.Minutes is { } m ? $", for {Minutes(m)}" : "");
        }
        else if (r.IsTime && r.Limit is { } limit)
        {
            title = $"{who} asks for more time for {limit.Name}";
            body = $"The time limit for today is used up" + (r.Program.Path.Length > 0 ? $" ({r.Program.Title})" : "") + $" · on {dev.Name}";
        }
        else if (r.IsYouTube && r.YouTube is { } y)
        {
            title = y.Scope == YouTubeAsk.ScopeChannel
                ? $"{who} asks to watch the channel {y.ChannelName ?? y.ChannelKey ?? "?"}"
                : $"{who} asks to watch “{y.Title ?? y.VideoId}”";
            body = (y.Scope == YouTubeAsk.ScopeChannel ? $"Video: {y.Title ?? y.VideoId}" : $"Channel: {y.ChannelName ?? y.ChannelKey ?? "unknown"}") + $" · on {dev.Name}";
        }
        else
        {
            title = $"{who} asks to use {r.Program.Title}";
            body = $"On {dev.Name}" + (r.BlockedByRuleText is { } why && why.StartsWith("default") ? " (a new program)" : "") +
                   (r.StartedBy is { } parent ? $", started by {parent.Title}" : "");
        }
        if (r.Note is { } note) body += $": “{note}”";
        Add(new NotificationRow
        {
            Id = Store.NewId("n"), DeviceId = dev.Id, Kind = NotificationKinds.Request, Title = title, Body = body, RequestId = req.Id,
            ActionRequired = true,
        });
    }

    /// <summary>News, nothing to do.</summary>
    public void AllowedOnPc(DeviceRow dev, RequestRow req, string scope)
    {
        var y = req.Request.YouTube!;
        Add(new NotificationRow
        {
            Id = Store.NewId("n"), DeviceId = dev.Id, Kind = NotificationKinds.Info, RequestId = req.Id,
            Title = scope == YouTubeAsk.ScopeChannel ? $"The channel {y.ChannelName ?? y.ChannelKey} was allowed on {dev.Name}" : $"“{y.Title ?? y.VideoId}” was allowed on {dev.Name}",
            Body = $"With the unlock password, when {(req.Request.UserName is { } u ? ShortUser(u) : "your child")} asked.",
        });
    }

    /// <summary>News, nothing to do.</summary>
    public void TimeAddedOnPc(DeviceRow dev, RequestRow req, int minutes)
    {
        var name = req.Request.Limit?.Name ?? "a time limit";
        Add(new NotificationRow
        {
            Id = Store.NewId("n"), DeviceId = dev.Id, Kind = NotificationKinds.Info, RequestId = req.Id,
            Title = minutes >= LimitRules.RestOfDay ? $"No limit for {name} today on {dev.Name}" : $"{LimitRules.Minutes(minutes)} more of {name} on {dev.Name}",
            Body = $"Added with the unlock password, for {(req.Request.UserName is { } u ? ShortUser(u) : "your child")}.",
        });
    }

    /// <summary>
    /// Waits until the parent makes a rule for the program (Allow…) or keeps it temporary (Not now).
    /// </summary>
    public void ProgramAllowedOnPc(DeviceRow dev, RequestRow req, DateTimeOffset until)
    {
        var who = req.Request.UserName is { } u ? ShortUser(u) : "your child";
        Add(new NotificationRow
        {
            Id = Store.NewId("n"), DeviceId = dev.Id, Kind = NotificationKinds.TemporaryAllow, RequestId = req.Id, ActionRequired = true,
            Key = TemporaryAllowKey(req.Id),
            Title = $"{req.Request.Program.Title} was temporarily allowed on {dev.Name}",
            Body = $"With the unlock password, for {who}, until {policy.FamilyTime(until)}. To keep it allowed, make a rule for it (Allow…).",
        });
    }

    static string TemporaryAllowKey(string requestId) => "temporary:" + requestId;

    /// <summary>One open notification per PC collects them until they are reviewed.</summary>
    public void NewPrograms(DeviceRow dev, IReadOnlyList<InventoryItem> items)
    {
        if (items.Count == 0) return;
        var key = "newPrograms:" + dev.Id;
        var open = store.OpenNotification(key);
        var paths = open?.DataJson is { } j ? (KcJson.Deserialize<List<string>>(j) ?? new()) : new List<string>();
        var titles = new List<string>();
        foreach (var i in items)
            if (!paths.Contains(i.Path, StringComparer.OrdinalIgnoreCase)) { paths.Add(i.Path); titles.Add(i.Title); }
        if (titles.Count == 0) return;
        var all = paths.Count;
        var names = paths.Select(p => store.GetInventoryItem(dev.Id, p)?.Item.Title ?? WinPath.FileName(p)).Distinct().ToList();
        var n = open ?? new NotificationRow { Id = Store.NewId("n"), DeviceId = dev.Id, Kind = NotificationKinds.NewPrograms, ActionRequired = true, Key = key };
        n.Title = all == 1 ? $"New program on {dev.Name}: {names[0]}" : $"{all} new programs on {dev.Name}";
        n.Body = (dev.DefaultAction == RuleAction.Block ? "Blocked until you allow them: " : "Allowed: ") +
                 string.Join(", ", names.Take(6)) + (names.Count > 6 ? $" and {names.Count - 6} more" : "");
        n.DataJson = KcJson.Serialize(paths);
        if (open is null) Add(n);
        else { n.Updated = Now; store.RefreshNotification(n); Dispatch(n); }
    }

    /// <summary>
    /// Lists only what is still new, or resolves the notification when nothing is. Not sent again anywhere.
    /// </summary>
    public void RefreshNewPrograms(DeviceRow dev)
    {
        var key = "newPrograms:" + dev.Id;
        if (store.OpenNotification(key) is not { } open) return;
        var still = store.GetNewInventory(dev.Id);
        if (still.Count == 0) { store.ResolveNotifications(null, key, "reviewed", Now); return; }
        var paths = open.DataJson is { } j ? (KcJson.Deserialize<List<string>>(j) ?? new()) : new List<string>();
        var stillPaths = still.Select(r => r.Item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = paths.Where(stillPaths.Contains).ToList();
        if (kept.Count == paths.Count) return;
        if (kept.Count == 0) kept = still.Select(r => r.Item.Path).ToList();
        var names = kept.Select(p => still.FirstOrDefault(r => r.Item.Path.Equals(p, StringComparison.OrdinalIgnoreCase))?.Item.Title ?? WinPath.FileName(p)).Distinct().ToList();
        open.Title = kept.Count == 1 ? $"New program on {dev.Name}: {names[0]}" : $"{kept.Count} new programs on {dev.Name}";
        open.Body = (dev.DefaultAction == RuleAction.Block ? "Blocked until you allow them: " : "Allowed: ") +
                    string.Join(", ", names.Take(6)) + (names.Count > 6 ? $" and {names.Count - 6} more" : "");
        open.DataJson = KcJson.Serialize(kept);
        store.RefreshNotification(open);
    }

    /// <summary>House rules when the family's PCs share one set of settings.</summary>
    string ProgramsPlace => store.Synced() ? "House rules › Programs" : "the PC's Programs tab";

    /// <summary>News, once per install. Later reports of the same install update it.</summary>
    public void Installed(DeviceRow dev, InstallReport report, bool first)
    {
        var key = $"install:{dev.Id}:{report.Id}";
        var who = report.UserName is { } u ? ShortUser(u) : "Your child";
        var folders = report.Folders.Count == 0 ? "nothing new yet" : string.Join(", ", report.Folders.Take(4)) + (report.Folders.Count > 4 ? $" and {report.Folders.Count - 4} more" : "");
        var title = $"{report.Name ?? report.Installer.Title} was installed on {dev.Name}";
        var body = $"{who} ran {report.Installer.FileName}, which you allowed, so what it installed is allowed too: {report.Programs.Count} " +
                   $"program{(report.Programs.Count == 1 ? "" : "s")} in {folders}. You can block it on {ProgramsPlace}.";
        if (store.OpenNotification(key) is { } open)
        {
            if (open.Title == title && open.Body == body) return;
            open.Title = title; open.Body = body; open.Updated = Now;
            store.RefreshNotification(open);
            return;
        }
        if (!first || report.Programs.Count == 0) return;
        Add(new NotificationRow { Id = Store.NewId("n"), DeviceId = dev.Id, Kind = NotificationKinds.Info, Key = key, Title = title, Body = body });
    }

    /// <summary>Tamper, uninstall, a program that could not be closed, a failing downtime screen.</summary>
    public void Alerts(DeviceRow dev, IEnumerable<AgentEvent> events)
    {
        foreach (var e in events)
        {
            string? title = e.Type switch
            {
                EventTypes.Tamper => $"Tamper alert on {dev.Name}",
                EventTypes.Uninstalled => $"KidsCtrl was uninstalled from {dev.Name}",
                EventTypes.KillFailed => $"A blocked program couldn't be closed on {dev.Name}",
                EventTypes.Downtime when e.Reason == DowntimeEvents.ScreenFailed => $"The downtime screen kept failing on {dev.Name}",
                _ => null,
            };
            if (title is null) continue;
            var key = $"alert:{dev.Id}:{e.Type}";
            var body = (e.Message ?? e.Reason ?? "") + (e.UserName is { } u ? $" ({ShortUser(u)})" : "");
            // A burst of the same alert, while the parent has not read the first: one notification, counted.
            var recent = store.ListNotifications(0, dev.Id, "all", null, 20).FirstOrDefault(x => x.Key == key && Now - x.Updated < AlertFold);
            if (recent != null && store.GetNotification(recent.Id, 0) is { } r0 && !AnyRead(recent.Id))
            {
                var count = (r0.DataJson is { } dj && int.TryParse(dj, out var c) ? c : 1) + 1;
                r0.Title = $"{title} ({count} times)";
                r0.Body = body;
                r0.DataJson = count.ToString();
                r0.Updated = Now;
                store.RefreshNotification(r0);
                Dispatch(r0);
                continue;
            }
            Add(new NotificationRow { Id = Store.NewId("n"), DeviceId = dev.Id, Kind = NotificationKinds.Alert, Title = title, Body = body, Key = key });
        }
    }

    bool AnyRead(string id) => store.ListParents().Any(p => store.GetNotification(id, p.Id)?.ReadAt != null);

    /// <summary>
    /// Windows on another time zone than the family's opens a notification ("Fix time zone!"), and back on it resolves it.
    /// </summary>
    public void StatusReported(DeviceRow dev, AgentStatus status)
    {
        var key = "timeZone:" + dev.Id;
        var matches = status.Family?.TimeZoneMatches;
        if (matches == true) { store.ResolveNotifications(null, key, "fixed", Now); return; }
        if (matches != false || store.OpenNotification(key) != null) return;
        Add(new NotificationRow
        {
            Id = Store.NewId("n"), DeviceId = dev.Id, Kind = NotificationKinds.TimeZone, ActionRequired = true, Key = key,
            Title = $"{dev.Name} is on another time zone",
            Body = $"It's set to {status.TimeZone?.Name ?? status.TimeZone?.Id ?? "another time zone"}, not the family's ({policy.FamilyTimeZone()}).",
        });
    }

    /// <summary>For this parent only, with what each of their browsers' push services said.</summary>
    public async Task<(NotificationRow Notification, List<PushOutcome> Pushes)> TestAsync(ParentRow me)
    {
        var n = new NotificationRow
        {
            Id = Store.NewId("n"), Kind = NotificationKinds.Test, Title = "KidsCtrl test notification",
            Body = "Notifications are working.",
        };
        Add(n, dispatch: false);
        return (n, await PushAsync(n, me.Id));
    }

    void Add(NotificationRow n, bool dispatch = true)
    {
        n.Created = n.Updated = Now;
        store.AddNotification(n);
        log.LogInformation("Notification {Id} ({Kind}): {Title}", n.Id, n.Kind, n.Title);
        if (dispatch) Dispatch(n);
    }

    // ------------------------------------------------------------------ channels

    /// <summary>
    /// Web Push to every browser a parent turned on, in the background. The page's own channel picks it up from the list.
    /// </summary>
    void Dispatch(NotificationRow n) => _ = Task.Run(async () =>
    {
        try { await PushAsync(n); }
        catch (Exception ex) { log.LogWarning(ex, "Sending notification {Id} failed", n.Id); }
    });

    /// <summary>
    /// Pushes to the browsers of every parent who wants them (or one parent, for a test), one after the other. Every push
    /// names the parent's email as the server's contact (VAPID). Without a usable one nothing is pushed. Each result is kept
    /// with the browser and logged.
    /// </summary>
    public async Task<List<PushOutcome>> PushAsync(NotificationRow n, long? onlyUser = null)
    {
        var outcomes = new List<PushOutcome>();
        foreach (var parent in store.ListParents().Where(p => onlyUser is null ? p.NotifyBrowser : p.Id == onlyUser))
        {
            var subs = store.PushSubscriptions(parent.Id);
            if (subs.Count == 0) continue;
            if (AdminValidation.PushContactProblem(parent.Email) is { } problem)
            {
                var paused = "Paused: " + problem;
                foreach (var sub in subs)
                {
                    store.PushResult(sub.Id, paused, Now);
                    outcomes.Add(new(sub.Id, WebPush.ServiceName(sub.Endpoint), false, false, paused));
                }
                log.LogWarning("Not pushing notification {Id} to {Count} browser(s) of {User}: no usable email on the account ({Email})",
                    n.Id, subs.Count, parent.Username, parent.Email ?? "none");
                continue;
            }
            var view = View(n, parent.Id);
            var payload = KcJson.SerializeToUtf8Bytes(new PushPayload(n.Id, n.Title, n.Body ?? "", n.Id, n.Kind, n.ActionRequired, "/#n=" + n.Id,
                // Browsers show at most two buttons. The rest is on the page.
                [.. view.Actions.Where(a => a.Quick).Take(2).Select(a => new PushAction(a.Id, a.Label))]));
            foreach (var sub in subs)
            {
                var service = WebPush.ServiceName(sub.Endpoint);
                var result = await push.SendAsync(sub, payload, "mailto:" + parent.Email, urgency: n.ActionRequired ? "high" : "normal");
                var ms = (long)result.Took.TotalMilliseconds;
                if (result.Ok)
                {
                    store.PushResult(sub.Id, null, Now);
                    log.LogInformation("Pushed notification {Id} to browser {Sub} ({Service}) in {Ms} ms", n.Id, sub.Id, service, ms);
                }
                else if (result.Gone)
                {
                    store.DeletePushSubscription(null, sub.Id, null);
                    log.LogInformation("Removed browser {Sub} ({Service}) of {User}: {Error}", sub.Id, service, parent.Username, result.Error);
                }
                else
                {
                    store.PushResult(sub.Id, result.Error, Now);
                    log.LogWarning("Push of notification {Id} to browser {Sub} ({Service}) of {User} failed after {Ms} ms: {Error}",
                        n.Id, sub.Id, service, parent.Username, ms, result.Error);
                }
                outcomes.Add(new(sub.Id, service, result.Ok, result.Gone, result.Error));
            }
        }
        return outcomes;
    }

    // ------------------------------------------------------------------ views and actions

    public NotificationView View(NotificationRow n, long userId, Func<RequestRow, RequestView>? requestView = null)
    {
        var dev = n.DeviceId is { } d ? store.GetDevice(d) : null;
        var req = n.RequestId is { } rid ? store.GetRequest(rid) : null;
        var actions = new List<NotificationAction>();
        var target = new NotificationTarget("notifications");
        if (n.Open)
        {
            switch (n.Kind)
            {
                case NotificationKinds.Request when req is { Status: RequestStatus.Pending }:
                    if (req.Request.IsYouTube)
                    {
                        actions.Add(new("approveVideo", "Allow the video", true, Primary: true));
                        if (req.Request.YouTube?.ChannelKey != null && dev?.YouTube.ChannelMode is "allowlist" or "blocklist")
                            actions.Add(new("approveChannel", "Allow the channel", true));
                    }
                    else if (req.Request.IsUnlock)
                        actions.Add(new("approve", "Allow " + Minutes(UnlockMinutes(req)), true, Primary: true));
                    else if (req.Request.IsTime)
                    {
                        actions.Add(new("approve15", "15 min more", true, Primary: true));
                        actions.Add(new("choose", "More…", false));
                    }
                    else
                    {
                        actions.Add(new("approve", "Allow", true, Primary: true));
                        actions.Add(new("choose", "Allow…", false));
                    }
                    actions.Add(new("deny", "Say no", true, Danger: true));
                    break;
                case NotificationKinds.NewPrograms:
                    actions.Add(new("review", "Review", false, Primary: true));
                    target = new("pc", n.DeviceId, "programs");
                    break;
                case NotificationKinds.TimeZone:
                    actions.Add(new("fixTimeZone", "Fix time zone!", true, Primary: true));
                    target = new("pc", n.DeviceId, "overview");
                    break;
                case NotificationKinds.TemporaryAllow:
                    actions.Add(new("allowRule", "Allow…", false, Primary: true));
                    actions.Add(new("keepTemporary", "Not now", true));
                    break;
            }
        }
        if (n.Kind == NotificationKinds.Alert) target = new("pc", n.DeviceId, "activity");
        else if (n.Kind is NotificationKinds.NewPrograms or NotificationKinds.TemporaryAllow) target = new("pc", n.DeviceId, "programs");
        else if (n.Kind is NotificationKinds.TimeZone) target = new("pc", n.DeviceId, "overview");
        return new NotificationView(n.Id, n.DeviceId, dev?.Name, n.Kind, n.Title, n.Body, n.Created, n.Updated, n.ActionRequired, n.Open,
            n.ResolvedAt, n.Resolution, n.ReadAt != null, n.ReadAt, n.ReadVia, n.DeliveredAt, n.DeliveredVia, actions, target,
            req != null && requestView != null ? requestView(req) : null);
    }

    /// <summary>What the child asked for, else an hour.</summary>
    static int UnlockMinutes(RequestRow req) => req.Request.Minutes ?? 60;

    /// <summary>
    /// A quick action from the bell, the Notifications page or a browser notification. Also marks the notification read
    /// through <paramref name="via"/>.
    /// </summary>
    public async Task<ActionOutcome> ActAsync(string id, string action, long userId, string via)
    {
        var n = store.GetNotification(id, userId) ?? throw AdminException.NotFound("Notification");
        store.MarkNotificationsRead(userId, [id], via, Now);
        if (!n.Open) return new(false, n.Resolution is { } r ? $"Already handled ({r})." : "Nothing to do.");
        switch (n.Kind, action)
        {
            // The page's Allow… made a rule for a program allowed with the parent password, or the parent keeps it temporary.
            case (NotificationKinds.TemporaryAllow, "ruleMade" or "keepTemporary"):
                store.ResolveNotifications(null, TemporaryAllowKey(n.RequestId!), action == "ruleMade" ? "ruleMade" : "keptTemporary", Now);
                return new(true, action == "ruleMade" ? "Marked as done." : "It stays allowed until downtime starts or the PC restarts.");
            case (NotificationKinds.Request, "deny"):
                await policy.DecideAsync(n.RequestId!, new DecisionBody { Decision = "deny" });
                return new(true, "Said no.");
            case (NotificationKinds.Request, "approve15"):
                await policy.DecideAsync(n.RequestId!, new DecisionBody { Decision = "approve", Minutes = 15 });
                return new(true, "15 minutes added.");
            case (NotificationKinds.Request, "approve" or "approveVideo" or "approveChannel"):
            {
                var req = store.GetRequest(n.RequestId!) ?? throw AdminException.NotFound("Request");
                if (req.Request.IsYouTube)
                {
                    var scope = action == "approveChannel" ? YouTubeAsk.ScopeChannel : YouTubeAsk.ScopeVideo;
                    await policy.DecideAsync(req.Id, new DecisionBody { Decision = "approve", Scope = scope });
                    return new(true, scope == YouTubeAsk.ScopeChannel ? "The channel is allowed." : "The video is allowed.");
                }
                if (req.Request.IsUnlock)
                {
                    await policy.DecideAsync(req.Id, new DecisionBody { Decision = "approve", Minutes = UnlockMinutes(req) });
                    return new(true, $"Unlocked for {Minutes(UnlockMinutes(req))}.");
                }
                // A program: the Allow dialog's recommended choice.
                var choice = policy.RuleChoicesFor(req.Request.Program, RuleAction.Allow, req.Request.StartedBy).FirstOrDefault(c => c.Recommended)
                             ?? throw AdminException.Conflict("No rule to suggest for this program. Open it to choose.");
                await policy.DecideAsync(req.Id, new DecisionBody
                {
                    Decision = "approve",
                    Rule = new RuleBody { Action = RuleAction.Allow, Type = choice.Rule.Type, Value = choice.Rule.Value, Conditions = choice.Rule.Conditions, AllowChildren = choice.Rule.AllowChildren },
                });
                return new(true, "Allowed: " + RuleText.Sentence(choice.Rule));
            }
            case (NotificationKinds.TimeZone, "fixTimeZone"):
                await policy.FixTimeZoneAsync(n.DeviceId!);
                return new(true, "The PC sets its time zone within a minute.");
            default:
                throw AdminException.BadRequest($"“{action}” isn't something this notification can do.");
        }
    }

    // ------------------------------------------------------------------ words

    /// <summary>"PC\name" -> "name".</summary>
    static string ShortUser(string user) => user.Contains('\\') ? user[(user.LastIndexOf('\\') + 1)..] : user;

    static string Minutes(int m) => m < 60 ? $"{m} min" : m % 60 == 0 ? $"{m / 60} h" : $"{m / 60} h {m % 60} min";
}

/// <summary>What a browser's service worker gets with a push (wwwroot/sw.js).</summary>
sealed record PushPayload(string Id, string Title, string Body, string Tag, string? Kind, bool RequireInteraction, string Url, List<PushAction> Actions);

sealed record PushAction(string Action, string Title);
