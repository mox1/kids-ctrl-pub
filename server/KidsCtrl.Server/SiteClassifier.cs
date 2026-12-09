using System.Net;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// Fills in each web activity site's Cloudflare categories (<c>site_info</c>). They come from Gateway's raw DNS log, which
/// records the categories of every name Gateway answers. For sites that the PCs' filters did not ask about, the server
/// asks its own Gateway location one DNS question and reads the log a few minutes later. This avoids the Intel API
/// (100 calls a month). Categories are kept 30 days. Needs the token's Account Analytics Read permission.
/// </summary>
public sealed class SiteClassifier(Store store, GatewaySync gateway, CloudflareApi api, ServerOptions options, ILogger<SiteClassifier> log) : BackgroundService
{
    public const string Source = "gateway-log";
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan KeepCategories = TimeSpan.FromDays(30);
    /// <summary>A site asked about but not in the log yet is asked about again after this, at most <see cref="MaxTries"/> times.</summary>
    public static readonly TimeSpan ProbeAgainAfter = TimeSpan.FromMinutes(30);
    /// <summary>Gateway logs a new location's questions only after a few minutes.</summary>
    public static readonly TimeSpan NewLocationSettles = TimeSpan.FromMinutes(5);
    /// <summary>A site that never showed up in the log is tried again after this long.</summary>
    public static readonly TimeSpan RetryFailedAfter = TimeSpan.FromDays(7);
    /// <summary>For a site that KidsCtrl has not asked about yet.</summary>
    public static readonly TimeSpan LookBack = TimeSpan.FromHours(24);
    const int MaxTries = 3, PerRound = 300, ProbesPerRound = 60;

    readonly SemaphoreSlim _wake = new(0, 1);
    // When the block page last made the server read the log for a site: at most once a minute per site.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _quickReads = new(StringComparer.OrdinalIgnoreCase);
    static readonly TimeSpan QuickReadEvery = TimeSpan.FromMinutes(1);

    /// <summary>The last round's result, for Settings and the Web activity tab.</summary>
    public SiteLookupStatus Status { get; private set; } = new("off", null, null);

    public void Request()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), options.Time, stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { log.LogWarning(ex, "Looking up websites' categories failed"); }
            try { await _wake.WaitAsync(Every, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// For the PC's block page: the most specific categories, and which of them the PC blocks. An unknown site gets a row
    /// and the log is read at once (at most once a minute per site), because the PC's own filter asked Gateway about it
    /// moments ago. The block page asks again while the answer is "looking".
    /// </summary>
    public async Task<SiteInfo> InfoAsync(DeviceRow dev, string host, CancellationToken ct)
    {
        var info = new SiteInfo { Host = host };
        var now = options.Time.GetUtcNow();
        if (gateway.Account() is not { } account) { info.State = "off"; return info; }
        bool refused = !GatewaySync.Status(store).IsOn;
        if (DnsWire.CheckableHost(host) is null) { info.State = "none"; return Judge(dev, info, [], (await gateway.CatalogAsync(ct)).Catalog); }
        var row = store.SiteInfo([host]).GetValueOrDefault(host);
        if (row?.Categories is null)
        {
            store.AddSite(host, now);
            if (!refused && now - _quickReads.GetValueOrDefault(host, DateTimeOffset.MinValue) >= QuickReadEvery)
            {
                _quickReads[host] = now;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var logged = await api.LoggedCategoriesAsync(account, [host], now - CloudflareApi.LogWindow, now, cts.Token);
                    if (logged.TryGetValue(host, out var ids)) store.SetSiteCategories(host, ids, Source, now);
                }
                catch (Exception ex) when (ex is CloudflareException or HttpRequestException or TaskCanceledException or OperationCanceledException) { }
                row = store.SiteInfo([host]).GetValueOrDefault(host);
            }
            if (row?.Categories is null && refused) { info.State = "off"; return info; }   // cannot be looked up now
            if (row?.Categories is null) { Request(); info.State = "looking"; return info; }
        }
        info.State = row.Categories.Count == 0 ? "none" : "known";
        return Judge(dev, info, row.Categories, (await gateway.CatalogAsync(ct)).Catalog);
    }

    static SiteInfo Judge(DeviceRow dev, SiteInfo info, List<int> ids, WebCategoryCatalog catalog)
    {
        var set = CategoryRuleSet.For(dev.Web, catalog);
        var (alwaysContent, alwaysSecurity) = catalog.Expand(dev.Web.AlwaysBlockedCategories);
        bool In(SortedSet<int>? s, int id, int? parent) => s != null && (s.Contains(id) || parent is int p && s.Contains(p));
        foreach (var (c, parent) in MostSpecific(catalog, ids))
            info.Categories.Add(new SiteCategoryInfo
            {
                Id = c.Id, Name = c.Name, Parent = parent?.Name,
                Blocked = In(set?.BlockedContent, c.Id, parent?.Id) || In(set?.BlockedSecurity, c.Id, parent?.Id),
                AlwaysBlocked = In(alwaysContent, c.Id, parent?.Id) || In(alwaysSecurity, c.Id, parent?.Id),
            });
        info.NotAllowed = set is { BlockAll: true } && !ids.Any(set.AllowedContent.Contains);
        return info;
    }

    public const string AlwaysAllowedWhy = "KidsCtrl always allows it";

    /// <summary>Blocked while YouTube is off. YouTube Music has its own switch.</summary>
    public static readonly IReadOnlySet<string> YouTubeHosts = new HashSet<string> { "youtube.com", "m.youtube.com", "youtu.be", "youtube-nocookie.com" };
    public const string YouTubeMusicHost = "music.youtube.com";

    /// <summary>Why the YouTube or YouTube Music switch blocks a host, or null.</summary>
    public static string? YouTubeSwitchBlocks(YouTubeSettings yt, string host) =>
        !yt.EnableYouTube && YouTubeHosts.Contains(host) ? "YouTube is turned off on this PC"
        : !yt.EnableYouTubeMusic && host == YouTubeMusicHost ? "YouTube Music is turned off on this PC"
        : null;

    /// <summary>The built-in ones, and the family's server at the address the PC last reported.</summary>
    public static List<string> AlwaysAllowed(DeviceRow dev) => BuiltInRules.Current.AlwaysAllowedSites(dev.Status?.Family?.ServerAddress);

    /// <summary>
    /// Decided the way the PC's Firefox extension decides: the always-open websites, the parent's lists (allowed wins),
    /// the YouTube switches, then the category filter (<paramref name="filterOn"/>) with the site's categories
    /// (<paramref name="ids"/>, null = not known yet).
    /// </summary>
    public static SiteStatus StatusNow(DeviceRow dev, string host, bool filterOn, List<int>? ids, WebCategoryCatalog catalog)
    {
        var web = dev.Web;
        bool Hit(string d) => host == d || host.EndsWith("." + d, StringComparison.Ordinal) || "www." + host == d;
        if (AlwaysAllowed(dev).Any(Hit)) return new(false, AlwaysAllowedWhy);
        bool listed = web.EffectiveAllowed().Any(Hit);
        if (!listed && web.EffectiveBlocked().Any(d => d != "*" && Hit(d))) return new(true, "On the blocked websites");
        if (YouTubeSwitchBlocks(dev.YouTube, host) is { } off) return new(true, off);
        if (listed) return new(false, "On the allowed websites");
        if (filterOn && CategoryRuleSet.For(web, catalog) is { } set)
        {
            if (ids is null) return new(null, "Its kind of website isn't known yet");
            var (alwaysContent, alwaysSecurity) = catalog.Expand(web.AlwaysBlockedCategories);
            bool In(SortedSet<int> s, int id, int? parent) => s.Contains(id) || parent is int p && s.Contains(p);
            var named = MostSpecific(catalog, ids);
            string Names(Func<WebCategory, WebCategory?, bool> which) => string.Join(", ", named.Where(x => which(x.Category, x.Parent)).Select(x => x.Category.Name));
            if (ids.Any(i => set.BlockedContent.Contains(i) || set.BlockedSecurity.Contains(i)))
            {
                var always = Names((c, p) => In(alwaysContent, c.Id, p?.Id) || In(alwaysSecurity, c.Id, p?.Id));
                return new(true, always.Length > 0 ? "Always blocked: " + always
                    : "Blocked kind of website: " + Names((c, p) => In(set.BlockedContent, c.Id, p?.Id) || In(set.BlockedSecurity, c.Id, p?.Id)));
            }
            if (!set.BlockAll) return new(false, null);
            return ids.Any(set.AllowedContent.Contains)
                ? new(false, "Allowed kind of website: " + Names((c, p) => In(set.AllowedContent, c.Id, p?.Id)))
                : new(true, ids.Count == 0 ? "It has no category, and only allowed categories open" : "Not one of the allowed kinds of websites");
        }
        return web.BlocksAll ? new(true, "Only the allowed websites open on this PC") : new(false, null);
    }

    /// <summary>
    /// A subcategory, not also its parent, each with its top-level category. Unknown IDs come last, by number.
    /// </summary>
    public static List<(WebCategory Category, WebCategory? Parent)> MostSpecific(WebCategoryCatalog catalog, IEnumerable<int> ids)
    {
        var set = ids.ToHashSet();
        var shown = new List<(WebCategory, WebCategory?)>();
        foreach (var c in catalog.Categories)
        {
            var subs = c.Subcategories.Where(s => set.Remove(s.Id)).ToList();
            bool top = set.Remove(c.Id);
            if (subs.Count > 0) shown.AddRange(subs.Select(s => (s, (WebCategory?)c)));
            else if (top) shown.Add((c, null));
        }
        shown.AddRange(set.Order().Select(i => (new WebCategory { Id = i, Name = "Category " + i }, (WebCategory?)null)));
        return shown;
    }

    /// <summary>New sites get a row, the log is read for those waiting, and the rest are asked about.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        var now = options.Time.GetUtcNow();
        store.AddActivitySites(now);
        if (gateway.Account() is not { } account) { Status = new("off", null, now); return; }
        if (GatewaySync.Status(store) is { State: KeyStatus.Refused } refused) { Status = new("error", refused.Why, refused.At); return; }
        var waiting = store.SitesNeedingCategories(now - KeepCategories, now - RetryFailedAfter, PerRound);
        // Addresses and home-network names have no category, so Cloudflare is never asked about them.
        foreach (var s in waiting.Where(s => DnsWire.CheckableHost(s.Host) is null)) store.SetSiteCategories(s.Host, [], "local", now);
        waiting = waiting.Where(s => DnsWire.CheckableHost(s.Host) is not null).ToList();
        if (waiting.Count == 0) { Status = new("ok", null, now); return; }

        // From just before the earliest question that still waits. A site never asked about: the last day, where the PCs'
        // own questions can already have its categories.
        var since = waiting.Min(s => s.ProbedAt ?? now - LookBack) - TimeSpan.FromMinutes(5);
        if (since < now - LookBack) since = now - LookBack;
        Dictionary<string, HashSet<int>> logged;
        try { logged = await api.LoggedCategoriesAsync(account, waiting.Select(s => s.Host).ToList(), since, now, ct); }
        catch (Exception ex) when (ex is CloudflareException or HttpRequestException or TaskCanceledException)
        {
            Status = new("error", ex.Message, now);
            log.LogWarning("Looking up websites' categories: {Error}", ex.Message);
            await gateway.NoteRefusalAsync(account, ex, ct);
            return;
        }
        int found = 0;
        foreach (var s in waiting.Where(s => logged.ContainsKey(s.Host)))
        {
            store.SetSiteCategories(s.Host, logged[s.Host], Source, now);
            found++;
        }

        var notLogged = waiting.Where(s => !logged.ContainsKey(s.Host)).ToList();
        foreach (var s in notLogged.Where(s => s.Tries >= MaxTries && s.ProbedAt < now - TimeSpan.FromHours(1)))
            store.SetSiteError(s.Host, "Gateway's DNS log never showed it. Is Gateway logging DNS queries (Zero Trust › Settings › Network › Activity logging)?");
        var ask = notLogged.Where(s => s.Tries < MaxTries && (s.ProbedAt is null || s.ProbedAt < now - ProbeAgainAfter)).Take(ProbesPerRound).ToList();
        int asked = 0;
        if (ask.Count > 0)
        {
            string doh;
            DateTimeOffset made;
            try { (doh, made) = await gateway.LookupLocationAsync(account, ct); }
            catch (Exception ex) when (ex is CloudflareException or HttpRequestException or TaskCanceledException)
            {
                Status = new("error", "Setting up the site-lookup location at Cloudflare failed: " + ex.Message, now);
                log.LogWarning("Setting up the site-lookup location at Cloudflare failed: {Error}", ex.Message);
                await gateway.NoteRefusalAsync(account, ex, ct);
                return;
            }
            if (now - made < NewLocationSettles) ask.Clear();
            foreach (var s in ask)
            {
                try { await api.ProbeAsync(doh, s.Host, ct); asked++; }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException)
                {
                    log.LogInformation("Asking Gateway about {Host} failed: {Error}", s.Host, ex.Message);
                }
                store.SiteProbed(s.Host, now);
            }
        }
        if (found + asked > 0) log.LogInformation("Website categories: {Found} found in Gateway's log, {Asked} asked about", found, asked);
        Status = new("ok", null, now);
    }
}

/// <param name="State">off (Cloudflare is not set up), ok, or error (Message says what).</param>
public sealed record SiteLookupStatus(string State, string? Message, DateTimeOffset? At);

/// <summary>Blocked is null when it depends on categories not known yet. Why is a few words.</summary>
public sealed record SiteStatus(bool? Blocked, string? Why);
