using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// Keeps KidsCtrl on every PC at this server's version (DESIGN.md §5, "Updating KidsCtrl on a PC"), unless a parent turned
/// it off. A minute after start and every 15 minutes, a PC with an older KidsCtrl gets an update request for this
/// version's setup, for when nobody uses the PC or at downtime. A request not carried out within a day is made again, so
/// a failed setup is tried daily. KidsCtrl only updates up.
/// </summary>
public sealed class AutoUpdate(Store store, PolicyService policy, Downloads downloads, ServerOptions options, ILogger<AutoUpdate> log) : BackgroundService
{
    /// <summary>"1" when a parent turned automatic updates off. They are on by default.</summary>
    public const string OffSetting = "auto_update_off";
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(15), Again = TimeSpan.FromDays(1);
    /// <summary>The first agent version that also updates once nobody uses the PC (<see cref="ClientUpdate.WhenIdle"/>).</summary>
    public static readonly Version IdleAgentVersion = new(0, 34, 0);

    public static bool On(Store store) => store.GetSetting(OffSetting) is null;

    /// <summary>The last logged reason, so that each reason is logged once, not every 15 minutes.</summary>
    string? _problem = "";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), options.Time, stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await CheckAsync(); }
            catch (Exception ex) { log.LogWarning(ex, "Checking the KidsCtrl version of each PC failed"); }
            try { await Task.Delay(Every, options.Time, stoppingToken); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Shown under Settings. Null when PCs update automatically.</summary>
    public static string? Problem(Store store, ClientUpdate? setup) =>
        !On(store) ? "Automatic updates are off."
        : setup is null || !Version.TryParse(setup.Version, out var v) ? $"The downloads folder has no KidsCtrl-Setup-{ApiVersion.ProductVersion}.exe."
        : v != ApiVersion.ProductVersion ? $"The downloads folder offers KidsCtrl-Setup-{setup.Version}.exe, not this server's version {ApiVersion.ProductVersion}."
        : null;

    /// <summary>Null means ask it.</summary>
    public static string? Skip(DeviceRow dev, Version target, DateTimeOffset now)
    {
        if (!Version.TryParse(dev.AgentVersion, out var running)) return "hasn't said which KidsCtrl it runs yet";
        if (running.CompareTo(target) >= 0)
            return running.CompareTo(target) == 0 ? "is up to date" : $"runs {running}, newer than this server's {target}: left alone, KidsCtrl only updates up";
        if (running < PolicyService.UpdateAgentVersion) return $"runs {running}, which can't update itself: run the setup on the PC once";
        if (dev.Update is { } u && Version.TryParse(u.Version, out var asked) && asked == target)
        {
            if (running < IdleAgentVersion) return $"was asked at {u.RequestedAt:yyyy-MM-dd HH:mm}Z to update at its next downtime (KidsCtrl {running} can't wait for idle)";
            if (now - u.RequestedAt < Again) return $"was asked at {u.RequestedAt:yyyy-MM-dd HH:mm}Z and hasn't updated yet";
            if (dev.LastSeen is not { } seen || now - seen > AdminEndpoints.OnlineWindow) return "is offline; a request older than a day is made again when it is back";
        }
        return null;
    }

    /// <summary>Returns how many PCs were asked to update.</summary>
    public async Task<int> CheckAsync()
    {
        var target = ApiVersion.ProductVersion;
        var setup = downloads.Setup();
        var problem = Problem(store, setup);
        if (problem != _problem)
        {
            if (problem != null) log.Log(On(store) ? LogLevel.Warning : LogLevel.Information, "PCs aren't updated to KidsCtrl {Version} automatically: {Problem}", target, problem);
            else log.LogInformation("PCs are updated to KidsCtrl {Version} automatically ({Url}, SHA-256 {Sha256})", target, setup!.Url, setup.Sha256);
            _problem = problem;
        }
        if (problem != null) return 0;
        var now = options.Time.GetUtcNow();
        int asked = 0;
        foreach (var dev in store.ListDevices())
        {
            if (Skip(dev, target, now) is { } why) { log.LogDebug("Automatic update: {Pc} ({Id}) {Why}", dev.Name, dev.Id, why); continue; }
            bool idle = Version.Parse(dev.AgentVersion!) >= IdleAgentVersion;
            var when = idle ? "once nobody uses the PC or at downtime" : "at the next downtime";
            var update = new ClientUpdate { Version = setup!.Version, Url = setup.Url, Sha256 = setup.Sha256, AtDowntime = true, WhenIdle = true, RequestedAt = now };
            await policy.PublishAsync(dev.Id, $"Update to KidsCtrl {target} automatically, {when}", tx => store.SetUpdate(dev.Id, update, tx));
            log.LogInformation("Asked {Pc} ({Id}) to update KidsCtrl {From} to {To} automatically, {When}{Again}", dev.Name, dev.Id, dev.AgentVersion, target, when,
                dev.Update is { } last && last.Version == setup.Version ? $"; again, the request of {last.RequestedAt:yyyy-MM-dd HH:mm}Z didn't update it" : "");
            asked++;
        }
        return asked;
    }
}
