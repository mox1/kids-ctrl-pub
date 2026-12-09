using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// Getting started: the steps a new parent goes through, each done by what the server sees, and the parent's own flags:
/// the tour, "Looks good" (ok:*), "Not for us" (skip:*), and "Don't show again" (hidden, which counts as complete). Once
/// every step is done the account is marked complete, so a PC added later does not open Getting started again.
/// </summary>
public static class Onboarding
{
    public static readonly string[] Flags = ["tour", "ok:bed", "ok:time", "ok:apps", "ok:web", "skip:ai", "skip:cf", "hidden"];
    const string Complete = "complete";

    public static OnboardingView View(Store store, long userId)
    {
        var flags = store.GetOnboardingFlags(userId);
        var devices = store.ListDevices();
        var shared = store.Synced() ? store.GetShared() : null;
        var pcs = devices.Select(d => new OnboardingPc(d.Id, d.Name, store.GetUsers(d.Id).Any(u => u.IsChild && !u.Disabled), d.Mode == PolicyMode.Enforce)).ToList();
        var any = pcs.Count > 0;
        // A House rules step is done by "Looks good", or by a change there: downtime on, or a limit with apps or websites
        // (a new server's default limits are empty).
        static bool Holds(LimitSettings? l) => l?.Categories.Any(c => c.Apps.Count > 0 || c.Sites.Count > 0) == true;
        var downtimeOn = shared != null ? shared.Downtime?.Enabled == true : devices.Any(d => d.Downtime?.Enabled == true);
        var limitsSet = shared != null ? Holds(shared.Limits) : devices.Any(d => Holds(d.Limits));
        var ai = store.GetSetting(AiChat.KeySetting) is { Length: > 0 };
        var cf = store.GetSetting(GatewaySync.TokenSetting) is { Length: > 0 };
        List<OnboardingStep> steps =
        [
            new("welcome", store.GetSetting(PolicyService.OnboardingSetting) != null || any),
            new("pc", any),
            new("kids", any && pcs.All(p => p.HasChild), Blocked: !any),
            new("bed", flags.Contains("ok:bed") || downtimeOn),
            new("time", flags.Contains("ok:time") || limitsSet),
            new("apps", flags.Contains("ok:apps")),
            new("web", flags.Contains("ok:web")),
            new("enforce", any && pcs.All(p => p.RulesOn), Blocked: !any),
            new("ai", ai || flags.Contains("skip:ai"), Skipped: !ai && flags.Contains("skip:ai")),
            new("cf", cf || flags.Contains("skip:cf"), Skipped: !cf && flags.Contains("skip:cf")),
        // Any request that a parent answered, because there are no practice questions.
            new("q", store.CountRequests("approved") + store.CountRequests("denied") > 0),
        ];
        var wasComplete = flags.Contains(Complete);
        var allDone = steps.All(s => s.Done);
        if (allDone && !wasComplete) store.SetOnboardingFlag(userId, Complete);
        var hidden = flags.Contains("hidden");
        // The call that finds every step done still shows the panel once, to say so.
        return new OnboardingView(Show: !hidden && !wasComplete, Hidden: hidden, Complete: wasComplete || allDone || hidden,
            TourDone: flags.Contains("tour"), Steps: steps, Pcs: pcs, Waiting: store.CountRequests("pending"));
    }
}
