using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>The token needs the Zero Trust: Edit permission.</summary>
public sealed record CloudflareAccount(string AccountId, string Token);

/// <summary>The HTTP status and Cloudflare's own message.</summary>
public sealed class CloudflareException(string message, HttpStatusCode status) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// The Cloudflare API calls KidsCtrl makes: Gateway's category list, and one DNS location plus one DNS rule per PC. Only
/// the server calls the API, and only when a parent changes something. The PCs ask their Gateway address over DoH.
/// </summary>
public sealed class CloudflareApi
{
    public const string BaseUrl = "https://api.cloudflare.com/client/v4/";
    readonly HttpClient _http;

    public CloudflareApi(ServerOptions options)
    {
        _http = options.CloudflareHandler is { } handler ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        _http.BaseAddress = new Uri(BaseUrl);
        _http.Timeout = TimeSpan.FromSeconds(20);
    }

    /// <summary>
    /// Listing Gateway's locations needs a valid account ID, a valid token and Zero Trust set up. When Cloudflare refuses,
    /// the message says why if Cloudflare can tell.
    /// </summary>
    public async Task CheckAsync(CloudflareAccount a, CancellationToken ct)
    {
        try { await SendAsync(a, HttpMethod.Get, "gateway/locations?per_page=1", null, ct); }
        catch (CloudflareException ex) when (ex.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            if (await TokenProblemAsync(a.Token, a.AccountId, ct) is { } problem) throw new CloudflareException(problem, ex.Status);
            throw new CloudflareException($"The token works, but Cloudflare refused it for Zero Trust on account {a.AccountId} ({ex.Message.TrimEnd('.')}). " +
                "Check the account ID, that Zero Trust is set up on that account (Zero Trust › choose the Free plan), and that the token has " +
                "Account › Zero Trust › Edit for that account.", ex.Status);
        }
    }

    /// <summary>Why Cloudflare's own token check refuses this token. Null when it is active and within its dates.</summary>
    public async Task<string?> TokenProblemAsync(string token, string? accountId, CancellationToken ct)
    {
        var (verify, _) = await SendRawAsync(token, HttpMethod.Get, "user/tokens/verify", null, ct);
        if (verify?["success"]?.GetValue<bool>() != true && !string.IsNullOrEmpty(accountId))
            (verify, _) = await SendRawAsync(token, HttpMethod.Get, $"accounts/{Uri.EscapeDataString(accountId)}/tokens/verify", null, ct);
        if (verify?["success"]?.GetValue<bool>() != true)
            return "Cloudflare doesn't recognize this token. Check that you copied all of it.";
        var result = verify["result"];
        var now = DateTimeOffset.UtcNow;
        static DateTimeOffset? Date(JsonNode? n) => n?.GetValue<string>() is { } s && DateTimeOffset.TryParse(s, out var d) ? d : null;
        if (result?["status"]?.GetValue<string>() is { } status && status != "active")
            return $"Cloudflare says this token is {status}. Turn it back on, or make a new one (My Profile › API Tokens).";
        if (Date(result?["not_before"]) is { } from && from > now)
            return $"This token can't be used before {from:yyyy-MM-dd HH:mm} UTC (its TTL start date). Edit the token on Cloudflare (My Profile › API Tokens › Edit › TTL) and clear the start date, or make a new one.";
        if (Date(result?["expires_on"]) is { } until && until < now)
            return $"This token expired on {until:yyyy-MM-dd HH:mm} UTC. Make a new one, or extend its TTL on Cloudflare.";
        return null;
    }

    /// <summary>ID and name.</summary>
    public async Task<List<(string Id, string Name)>> AccountsAsync(string token, CancellationToken ct)
    {
        var (envelope, status) = await SendRawAsync(token, HttpMethod.Get, "accounts?per_page=50", null, ct);
        if (envelope?["success"]?.GetValue<bool>() != true)
            throw new CloudflareException(await TokenProblemAsync(token, null, ct) ?? "Cloudflare didn't say which accounts this token can use: paste the account ID.", status);
        return envelope["result"] is JsonArray list
            ? list.OfType<JsonObject>().Select(x => (x["id"]?.GetValue<string>() ?? "", x["name"]?.GetValue<string>() ?? "")).Where(x => x.Item1.Length > 0).ToList()
            : [];
    }

    /// <summary>With each one's class: free, premium...</summary>
    public async Task<List<WebCategory>> CategoriesAsync(CloudflareAccount a, CancellationToken ct)
    {
        var result = await SendAsync(a, HttpMethod.Get, "gateway/categories", null, ct);
        var list = new List<WebCategory>();
        if (result is not JsonArray items) return list;
        foreach (var item in items.OfType<JsonObject>())
        {
            var c = Category(item);
            if (item["subcategories"] is JsonArray subs) c.Subcategories = subs.OfType<JsonObject>().Select(Category).ToList();
            list.Add(c);
        }
        return list;

        static WebCategory Category(JsonObject o) => new()
        {
            Id = o["id"]?.GetValue<int>() ?? 0, Name = o["name"]?.GetValue<string>() ?? "", Class = o["class"]?.GetValue<string>(),
            Description = o["description"]?.GetValue<string>(),
        };
    }

    /// <summary>A location reached only over DoH, with no network addresses to register.</summary>
    public async Task<(string Id, string DohSubdomain)> CreateLocationAsync(CloudflareAccount a, string name, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["name"] = name,
            ["client_default"] = false,
            ["ecs_support"] = false,
            ["endpoints"] = new JsonObject
            {
                ["doh"] = new JsonObject { ["enabled"] = true, ["require_token"] = false },
                ["dot"] = new JsonObject { ["enabled"] = false },
                ["ipv4"] = new JsonObject { ["enabled"] = false },
                ["ipv6"] = new JsonObject { ["enabled"] = false },
            },
        };
        var r = await SendAsync(a, HttpMethod.Post, "gateway/locations", body, ct);
        var id = r?["id"]?.GetValue<string>();
        var doh = r?["doh_subdomain"]?.GetValue<string>();
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(doh)) throw new CloudflareException("Cloudflare made the location but didn't say its DNS-over-HTTPS address.", HttpStatusCode.OK);
        return (id, doh);
    }

    /// <summary>
    /// The location with this name, if any. Cloudflare refuses a second location with a name in use.
    /// </summary>
    public async Task<(string Id, string DohSubdomain, DateTimeOffset? Made)?> FindLocationAsync(CloudflareAccount a, string name, CancellationToken ct)
    {
        if (await SendAsync(a, HttpMethod.Get, "gateway/locations", null, ct) is not JsonArray list) return null;
        foreach (var l in list.OfType<JsonObject>())
            if (l["name"]?.GetValue<string>() == name && l["id"]?.GetValue<string>() is { Length: > 0 } id && l["doh_subdomain"]?.GetValue<string>() is { Length: > 0 } doh)
                return (id, doh, Timestamps.TryParse(l["created_at"]?.GetValue<string>()));
        return null;
    }

    /// <summary>It can be deleted on Cloudflare's dashboard.</summary>
    public async Task<bool> LocationExistsAsync(CloudflareAccount a, string id, CancellationToken ct)
    {
        try { await SendAsync(a, HttpMethod.Get, "gateway/locations/" + Uri.EscapeDataString(id), null, ct); return true; }
        catch (CloudflareException ex) when (ex.Status == HttpStatusCode.NotFound) { return false; }
    }

    public Task DeleteLocationAsync(CloudflareAccount a, string id, CancellationToken ct) => SendAsync(a, HttpMethod.Delete, "gateway/locations/" + Uri.EscapeDataString(id), null, ct);

    /// <summary>Cloudflare's limit for one request on the raw DNS log.</summary>
    public static readonly TimeSpan LogWindow = TimeSpan.FromHours(3);

    /// <summary>
    /// The categories that Gateway's raw DNS log recorded for these names in the time range: name → category IDs (empty =
    /// no category). Names not in the log are left out. Read in <see cref="LogWindow"/> pieces. Needs the token's Account
    /// Analytics Read permission.
    /// </summary>
    public async Task<Dictionary<string, HashSet<int>>> LoggedCategoriesAsync(CloudflareAccount a, IReadOnlyCollection<string> names,
        DateTimeOffset since, DateTimeOffset until, CancellationToken ct)
    {
        const string query = """
            query($account: String!, $from: Time!, $to: Time!, $names: [String!]) { viewer { accounts(filter: {accountTag: $account}) {
              cf1GatewayDnsRawGroups(limit: 10000, filter: {datetime_geq: $from, datetime_lt: $to, destination_in: $names}) {
                dimensions { destination queryCategoryIds } } } } }
            """;
        static string Time(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var result = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        for (var from = since; from < until; from += LogWindow)
        {
            var to = from + LogWindow < until ? from + LogWindow : until;
            foreach (var chunk in names.Where(n => !result.ContainsKey(n)).Chunk(100))
            {
                var body = new JsonObject
                {
                    ["query"] = query,
                    ["variables"] = new JsonObject
                    {
                        ["account"] = a.AccountId, ["from"] = Time(from), ["to"] = Time(to),
                        ["names"] = new JsonArray(chunk.Select(n => (JsonNode)n).ToArray()),
                    },
                };
                var (envelope, status) = await SendRawAsync(a.Token, HttpMethod.Post, "graphql", body, ct);
                if (envelope?["errors"] is JsonArray { Count: > 0 } errors)
                {
                    var first = errors[0]?["message"]?.GetValue<string>() ?? "error";
                    throw new CloudflareException(first.Contains("not authorized", StringComparison.OrdinalIgnoreCase)
                        ? "The token can't read Gateway's DNS log: add Account › Account Analytics › Read to it (My Profile › API Tokens › Edit)."
                        : "Cloudflare couldn't read Gateway's DNS log: " + first, status == HttpStatusCode.OK ? HttpStatusCode.Forbidden : status);
                }
                if ((int)status is < 200 or >= 300) throw new CloudflareException($"Cloudflare answered {(int)status} reading Gateway's DNS log.", status);
                var rows = envelope?["data"]?["viewer"]?["accounts"]?[0]?["cf1GatewayDnsRawGroups"] as JsonArray ?? [];
                foreach (var row in rows)
                {
                    var name = row?["dimensions"]?["destination"]?.GetValue<string>()?.TrimEnd('.').ToLowerInvariant();
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!result.TryGetValue(name, out var ids)) result[name] = ids = [];
                    if (row?["dimensions"]?["queryCategoryIds"] is JsonArray list)
                        foreach (var id in list) if (id?.GetValue<int>() is int i and > 0) ids.Add(i);
                }
            }
        }
        return result;
    }

    /// <summary>One DNS question to a location, so that Gateway logs the name with its categories.</summary>
    public async Task ProbeAsync(string dohUrl, string host, CancellationToken ct)
    {
        using var content = new ByteArrayContent(DnsWire.Query(host));
        content.Headers.ContentType = new MediaTypeHeaderValue(DnsWire.MediaType);
        using var request = new HttpRequestMessage(HttpMethod.Post, dohUrl) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(DnsWire.MediaType));
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        DnsWire.Parse(await response.Content.ReadAsByteArrayAsync(ct));
    }

    /// <summary>Blocks what <paramref name="traffic"/> matches with 0.0.0.0 (its block page off).</summary>
    public async Task<string> CreateRuleAsync(CloudflareAccount a, string name, string traffic, CancellationToken ct)
    {
        var r = await SendAsync(a, HttpMethod.Post, "gateway/rules", RuleBody(name, traffic), ct);
        return r?["id"]?.GetValue<string>() is { Length: > 0 } id ? id : throw new CloudflareException("Cloudflare made the rule but didn't say its ID.", HttpStatusCode.OK);
    }

    public Task UpdateRuleAsync(CloudflareAccount a, string id, string name, string traffic, CancellationToken ct) =>
        SendAsync(a, HttpMethod.Put, "gateway/rules/" + Uri.EscapeDataString(id), RuleBody(name, traffic), ct);

    public Task DeleteRuleAsync(CloudflareAccount a, string id, CancellationToken ct) => SendAsync(a, HttpMethod.Delete, "gateway/rules/" + Uri.EscapeDataString(id), null, ct);

    static JsonObject RuleBody(string name, string traffic) => new()
    {
        ["name"] = name,
        ["description"] = "Made by KidsCtrl for one PC's website categories. KidsCtrl changes it when the parent does; edits here are overwritten.",
        ["action"] = "block",
        ["enabled"] = true,
        ["filters"] = new JsonArray("dns"),
        ["traffic"] = traffic,
        ["rule_settings"] = new JsonObject { ["block_page_enabled"] = false },
    };

    /// <summary>Cloudflare's envelope ({success, errors, messages, result}) and the HTTP status. Never throws for an error answer.</summary>
    async Task<(JsonNode? Envelope, HttpStatusCode Status)> SendRawAsync(string token, HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonNode? envelope = null;
        try { envelope = text.Length > 0 ? JsonNode.Parse(text) : null; } catch (JsonException) { }
        return (envelope, response.StatusCode);
    }

    /// <summary>Returns the envelope's "result". Cloudflare's own error messages become the exception's message.</summary>
    async Task<JsonNode?> SendAsync(CloudflareAccount a, HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        var (envelope, status) = await SendRawAsync(a.Token, method, $"accounts/{Uri.EscapeDataString(a.AccountId)}/{path}", body, ct);
        if ((int)status is >= 200 and < 300 && envelope?["success"]?.GetValue<bool>() != false) return envelope?["result"];
        var errors = envelope?["errors"] is JsonArray list
            ? string.Join("; ", list.OfType<JsonObject>().Select(e => $"{e["message"]?.GetValue<string>()} ({e["code"]})"))
            : null;
        throw new CloudflareException(status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Cloudflare refused the token" + (errors is { Length: > 0 } ? ": " + errors : ""),
            _ => $"Cloudflare answered {(int)status}" + (errors is { Length: > 0 } ? ": " + errors : ""),
        }, status);
    }
}

/// <summary>
/// Keeps each PC's Cloudflare Gateway objects in line with its Websites settings: one DNS location (its own DoH address)
/// and one DNS rule that blocks its categories (<see cref="CategoryRuleSet"/>). It calls Cloudflare only for changes:
/// when a parent saves, at start, and every few minutes while something failed. A changed rule gives the PC a new
/// revision with the new filter version, so it forgets the answers it kept. Objects of removed PCs are deleted too.
/// </summary>
public sealed class GatewaySync(Store store, PolicyService policy, CloudflareApi api, ServerOptions options, ILogger<GatewaySync> log) : BackgroundService
{
    public const string AccountSetting = "cloudflare_account_id";
    public const string TokenSetting = "cloudflare_token";
    /// <summary>Kept until a parent saves a token that works.</summary>
    public const string RefusedSetting = "cloudflare_token_refused";
    /// <summary>The location that the server asks about websites (SiteClassifier): its ID and DoH subdomain.</summary>
    public const string LookupLocationSetting = "cloudflare_lookup_location", LookupDohSetting = "cloudflare_lookup_doh",
        LookupMadeSetting = "cloudflare_lookup_made";
    public const string LookupLocationName = "KidsCtrl: site lookups";
    /// <summary>How long the lookup location counts as still there after the server last saw it.</summary>
    public static readonly TimeSpan LookupSeenFor = TimeSpan.FromHours(1);
    static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
    static readonly TimeSpan CatalogKept = TimeSpan.FromHours(24);

    readonly SemaphoreSlim _wake = new(0, 1);
    readonly SemaphoreSlim _running = new(1, 1);
    (WebCategoryCatalog Catalog, DateTimeOffset At)? _catalog;
    DateTimeOffset _lookupSeen;

    public CloudflareAccount? Account() =>
        store.GetSetting(AccountSetting) is { Length: > 0 } id && store.GetSetting(TokenSetting) is { Length: > 0 } token ? new(id, token) : null;

    /// <summary>
    /// A Cloudflare account is saved and its token is not refused. While it is refused, nothing goes to Cloudflare and
    /// categories cannot change, but the PCs keep theirs because Cloudflare goes on applying the rules.
    /// </summary>
    public static KeyStatus Status(Store store, Tx? tx = null) =>
        store.GetSetting(AccountSetting, tx) is not { Length: > 0 } || store.GetSetting(TokenSetting, tx) is not { Length: > 0 } ? new(KeyStatus.NoKey)
        : KeyStatus.Refusal(store, RefusedSetting, tx) ?? new(KeyStatus.On);

    public static string CategoriesOffMessage(KeyStatus status) => status.State == KeyStatus.Refused
        ? "Cloudflare refused the saved API token, so the categories cannot change. Save a token that works under Settings › Website categories. Until then, the PCs keep the categories they have."
        : "Website categories need Cloudflare. Set it up under Settings › Website categories first.";

    /// <summary>
    /// Cloudflare's own token check says whether the token stopped working (then it counts as refused) or only this call failed.
    /// </summary>
    public async Task NoteRefusalAsync(CloudflareAccount account, Exception ex, CancellationToken ct)
    {
        if (ex is not CloudflareException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }) return;
        try { await api.CheckAsync(account, ct); }
        catch (CloudflareException check) when (check.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            if (!KeyStatus.Refuse(store, RefusedSetting, check.Message, options.Time.GetUtcNow())) return;
            log.LogWarning("Cloudflare refused the saved API token: {Why} Website categories cannot change until a parent saves a token that works.", check.Message);
            // Cloudflare's AI category cannot be looked up any more, so stop sending those sites to AI-Chat.
            if (store.GetSetting(AiChat.RedirectCategorySetting) != null)
                await policy.PublishAllAsync("AI websites by Cloudflare category no longer go to AI-Chat: Cloudflare refused the API token");
        }
        catch (Exception e) when (e is CloudflareException or HttpRequestException or TaskCanceledException) { }
    }

    /// <summary>Several asks in a row are one sync.</summary>
    public void Request()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(3), options.Time, stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            bool failed;
            try { failed = !await SyncAllAsync(stoppingToken); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { log.LogWarning(ex, "Syncing the category filters with Cloudflare failed"); failed = true; }
            try { await _wake.WaitAsync(failed ? RetryAfter : Timeout.InfiniteTimeSpan, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>The account's own list (kept 24 hours), else the built-in copy.</summary>
    public async Task<(WebCategoryCatalog Catalog, bool FromAccount)> CatalogAsync(CancellationToken ct)
    {
        var now = options.Time.GetUtcNow();
        if (Account() is not { } account) return (WebCategoryCatalog.BuiltIn, false);
        if (!Status(store).IsOn) return (_catalog?.Catalog ?? WebCategoryCatalog.BuiltIn, _catalog != null);
        if (_catalog is { } kept && now - kept.At < CatalogKept) return (kept.Catalog, true);
        try
        {
            var categories = await api.CategoriesAsync(account, ct);
            if (categories.Count == 0) return (WebCategoryCatalog.BuiltIn, false);
            var catalog = WebCategoryCatalog.FromAccount(categories);
            _catalog = (catalog, now);
            return (catalog, true);
        }
        catch (Exception ex) when (ex is CloudflareException or HttpRequestException or TaskCanceledException)
        {
            log.LogWarning("Reading Cloudflare's category list failed, using the built-in one: {Error}", ex.Message);
            return (_catalog?.Catalog ?? WebCategoryCatalog.BuiltIn, _catalog != null);
        }
    }

    /// <summary>After the account changed.</summary>
    public void ForgetCatalog() => _catalog = null;

    /// <summary>False when something failed. It is tried again later.</summary>
    public async Task<bool> SyncAllAsync(CancellationToken ct)
    {
        // A refused token: nothing to do until a parent saves one that works.
        if (Status(store).State == KeyStatus.Refused) return true;
        await _running.WaitAsync(ct);
        try
        {
            var account = Account();
            var catalog = (await CatalogAsync(ct)).Catalog;
            bool ok = true;
            var devices = store.ListDevices().ToDictionary(d => d.Id);
            foreach (var row in store.ListGatewayDevices().Where(r => !devices.ContainsKey(r.DeviceId)))
                ok &= await RemoveAsync(account, row, publish: false, ct);
            foreach (var dev in devices.Values)
            {
                var set = account is null ? null : CategoryRuleSet.For(dev.Web, catalog);
                var row = store.GetGatewayDevice(dev.Id);
                if (set is null) { if (row != null) ok &= await RemoveAsync(account, row, publish: true, ct); }
                else ok &= await EnsureAsync(account!, dev, set, row, ct);
            }
            return ok;
        }
        finally { _running.Release(); }
    }

    async Task<bool> EnsureAsync(CloudflareAccount account, DeviceRow dev, CategoryRuleSet set, GatewayDeviceRow? row, CancellationToken ct)
    {
        row ??= new GatewayDeviceRow { DeviceId = dev.Id };
        if (row.LocationId != null && row.RuleId != null && row.Error is null && row.Traffic == set.Traffic(row.LocationId)) return true;
        var name = "KidsCtrl: " + dev.Name;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (row.LocationId is null || row.DohSubdomain is null)
                    {
                        // A rule for a location that is gone matches nothing, so it is replaced with the location.
                        if (row.RuleId != null) await IgnoreMissing(api.DeleteRuleAsync(account, row.RuleId, ct));
                        row.RuleId = null;
                        (row.LocationId, row.DohSubdomain) = await api.CreateLocationAsync(account, $"{name} ({dev.Id})", ct);
                        store.SaveGatewayDevice(row);   // never lose an object made at Cloudflare
                        log.LogInformation("Cloudflare: made Gateway location {Location} for {Device}", row.LocationId, dev.Name);
                    }
                    var traffic = set.Traffic(row.LocationId);
                    if (row.RuleId is null)
                    {
                        row.RuleId = await api.CreateRuleAsync(account, $"{name} › categories ({dev.Id})", traffic, ct);
                        store.SaveGatewayDevice(row);
                    }
                    else await api.UpdateRuleAsync(account, row.RuleId, $"{name} › categories ({dev.Id})", traffic, ct);
                    var now = options.Time.GetUtcNow();
                    bool changed = row.Traffic != traffic || row.Version is null;
                    row.Traffic = traffic;
                    if (changed) { row.Version = Hash(traffic); row.Since = now; }
                    row.BlockAll = set.BlockAll;
                    row.Synced = now;
                    row.Error = null;
                    row.ErrorAt = null;
                    store.SaveGatewayDevice(row);
                    log.LogInformation("Cloudflare: category rule for {Device} is {Traffic}", dev.Name, traffic);
                    if (changed) await policy.PublishAsync(dev.Id, "website categories at Cloudflare");
                    return true;
                }
                catch (CloudflareException ex) when (ex.Status == HttpStatusCode.NotFound && attempt == 0)
                {
                    // Deleted on Cloudflare's dashboard: make again what is gone.
                    log.LogWarning("Cloudflare: {Device}'s Gateway rule or location is gone, making it again", dev.Name);
                    if (row.LocationId != null && !await api.LocationExistsAsync(account, row.LocationId, ct)) row.LocationId = row.DohSubdomain = null;
                    row.RuleId = null;
                }
            }
        }
        catch (Exception ex) when (ex is CloudflareException or HttpRequestException or TaskCanceledException)
        {
            row.Error = ex.Message;
            row.ErrorAt = options.Time.GetUtcNow();
            store.SaveGatewayDevice(row);
            log.LogWarning("Cloudflare: setting up {Device}'s category filter failed: {Error}", dev.Name, ex.Message);
            await NoteRefusalAsync(account, ex, ct);
            return false;
        }
    }

    /// <summary>Already gone counts as done. Then deletes its row.</summary>
    async Task<bool> RemoveAsync(CloudflareAccount? account, GatewayDeviceRow row, bool publish, CancellationToken ct)
    {
        if (account != null)
        {
            try
            {
                if (row.RuleId != null) await IgnoreMissing(api.DeleteRuleAsync(account, row.RuleId, ct));
                if (row.LocationId != null) await IgnoreMissing(api.DeleteLocationAsync(account, row.LocationId, ct));
            }
            catch (Exception ex) when (ex is CloudflareException or HttpRequestException or TaskCanceledException)
            {
                row.Error = ex.Message;
                row.ErrorAt = options.Time.GetUtcNow();
                store.SaveGatewayDevice(row);
                log.LogWarning("Cloudflare: removing a category filter failed: {Error}", ex.Message);
                await NoteRefusalAsync(account, ex, ct);
                return false;
            }
        }
        store.DeleteGatewayDevice(row.DeviceId);
        if (publish && store.GetDevice(row.DeviceId) != null && row.RuleId != null) await policy.PublishAsync(row.DeviceId, "website categories off");
        return true;
    }

    static async Task IgnoreMissing(Task call)
    {
        try { await call; }
        catch (CloudflareException ex) when (ex.Status == HttpStatusCode.NotFound) { }
    }

    /// <summary>
    /// Deletes every PC's objects and the lookup location, with the account they were made with. Null (a refused token):
    /// only forgets them, and the parent deletes them on Cloudflare's dashboard.
    /// </summary>
    public async Task<bool> RemoveAllAsync(CloudflareAccount? account, CancellationToken ct)
    {
        await _running.WaitAsync(ct);
        try
        {
            bool ok = true;
            foreach (var row in store.ListGatewayDevices()) ok &= await RemoveAsync(account, row, publish: true, ct);
            if (store.GetSetting(LookupLocationSetting) is { } lookup)
            {
                try
                {
                    if (account != null) await IgnoreMissing(api.DeleteLocationAsync(account, lookup, ct));
                    store.DeleteSetting(LookupLocationSetting);
                    store.DeleteSetting(LookupDohSetting);
                    store.DeleteSetting(LookupMadeSetting);
                }
                catch (Exception ex) when (ex is CloudflareException or HttpRequestException or TaskCanceledException)
                {
                    log.LogWarning("Cloudflare: removing the site-lookup location failed: {Error}", ex.Message);
                    ok = false;
                }
            }
            return ok;
        }
        finally { _running.Release(); }
    }

    /// <summary>
    /// The DoH address of the location the server asks about websites, made the first time it is needed. A location name
    /// can be used once per account, so another server on the same account shares it. Either server can delete it, so it
    /// is checked every hour while in use and made again if gone. It has no rule: it only answers, and Gateway's log keeps
    /// each name's categories. Gateway does not log a new location's questions for its first minutes.
    /// </summary>
    public async Task<(string DohUrl, DateTimeOffset Made)> LookupLocationAsync(CloudflareAccount account, CancellationToken ct)
    {
        await _running.WaitAsync(ct);
        try
        {
            var now = options.Time.GetUtcNow();
            if (store.GetSetting(LookupLocationSetting) is { Length: > 0 } kept && store.GetSetting(LookupDohSetting) is { Length: > 0 } known)
            {
                if (now - _lookupSeen >= LookupSeenFor && await api.LocationExistsAsync(account, kept, ct)) _lookupSeen = now;
                if (now - _lookupSeen < LookupSeenFor)
                    return ($"https://{known}.cloudflare-gateway.com/dns-query", Timestamps.TryParse(store.GetSetting(LookupMadeSetting)) ?? DateTimeOffset.MinValue);
                log.LogWarning("Cloudflare: the site-lookup location {Location} is gone, setting it up again", kept);
            }
            string id, sub;
            DateTimeOffset made;
            if (await api.FindLocationAsync(account, LookupLocationName, ct) is { } found)
            {
                (id, sub, made) = (found.Id, found.DohSubdomain, found.Made ?? now);
                log.LogInformation("Cloudflare: using the account's site-lookup location {Location}", id);
            }
            else
            {
                (id, sub) = await api.CreateLocationAsync(account, LookupLocationName, ct);
                made = now;
                log.LogInformation("Cloudflare: made the site-lookup location {Location}", id);
            }
            store.SetSetting(LookupLocationSetting, id);
            store.SetSetting(LookupDohSetting, sub);
            store.SetSetting(LookupMadeSetting, Timestamps.ToText(made));
            _lookupSeen = now;
            return ($"https://{sub}.cloudflare-gateway.com/dns-query", made);
        }
        finally { _running.Release(); }
    }

    static string Hash(string traffic) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(traffic)))[..16].ToLowerInvariant();

    public CategoryFilterView Status(DeviceRow dev)
    {
        var account = Account();
        var catalog = _catalog?.Catalog ?? WebCategoryCatalog.BuiltIn;
        var set = CategoryRuleSet.For(dev.Web, catalog);
        var row = store.GetGatewayDevice(dev.Id);
        if (set is null) return new("off", null, null);
        if (account is null) return new("needsCloudflare", null, null);
        if (row?.Error is { } error) return new("error", error, row.ErrorAt);
        if (row?.Filter is { } f && row.Traffic == set.Traffic(row.LocationId!)) return new("active", null, f.Since);
        return new("pending", null, null);
    }
}

/// <param name="State">off (nothing to filter), needsCloudflare, pending (being set up), active, error.</param>
public sealed record CategoryFilterView(string State, string? Message, DateTimeOffset? Since);
