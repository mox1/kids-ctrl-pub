using System.Collections.Concurrent;
using System.Net.Http.Headers;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Core;

/// <summary>An interface so that tests can answer for Cloudflare.</summary>
public interface IDohClient
{
    Task<DnsWire.Answer> QueryAsync(string dohUrl, string host, CancellationToken ct);
}

/// <summary>RFC 8484: a POST of the DNS question, the DNS answer back.</summary>
public sealed class HttpDohClient(HttpClient http) : IDohClient
{
    public async Task<DnsWire.Answer> QueryAsync(string dohUrl, string host, CancellationToken ct)
    {
        using var content = new ByteArrayContent(DnsWire.Query(host));
        content.Headers.ContentType = new MediaTypeHeaderValue(DnsWire.MediaType);
        using var request = new HttpRequestMessage(HttpMethod.Post, dohUrl) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(DnsWire.MediaType));
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return DnsWire.Parse(await response.Content.ReadAsByteArrayAsync(ct));
    }
}

/// <summary>
/// The PC's category filter: the PC asks its own Cloudflare Gateway address (<see cref="CategoryFilter"/>) for the site,
/// and Gateway answers 0.0.0.0 when its rule blocks the site's category. Answers are kept in agent.db for 24 hours per
/// filter version, so a site costs one DNS question a day. Answers from the first minutes after a change are not kept,
/// because Gateway can still answer with the old rule. The Firefox extension asks before a site that the lists do not
/// decide opens.
/// </summary>
public sealed class SiteChecker(AgentStore store, Func<CategoryFilter?> filter, IDohClient doh, TimeProvider time, ILogger log)
{
    /// <summary>The page waits meanwhile.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    // Several frames asking at once share one question. Not a cache: an entry lives while its question does.
    readonly ConcurrentDictionary<(string Host, string Version), Task<bool?>> _asking = new();
    long _lastWarnTicks;

    /// <summary>
    /// True: the site's category is blocked. False: it is not. Null: no filter, a site not to ask about, or Cloudflare could
    /// not be asked. The caller then decides by the mode.
    /// </summary>
    public Task<bool?> CheckAsync(string? site, CancellationToken ct = default)
    {
        if (filter() is not { } f || string.IsNullOrEmpty(f.DohUrl) || DnsWire.CheckableHost(site) is not { } host)
            return Task.FromResult<bool?>(null);
        var now = time.GetUtcNow();
        if (store.SiteVerdict(host, f.Version, now - CategoryFilter.KeepAnswers) is { } kept) return Task.FromResult<bool?>(kept);
        var key = (host, f.Version);
        // Added before the question starts, and removed (only this entry) once it has an answer.
        var mine = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asking = _asking.GetOrAdd(key, mine.Task);
        if (asking != mine.Task) return asking;
        _ = AnswerAsync();
        return mine.Task;

        async Task AnswerAsync()
        {
            bool? blocked = null;
            try { blocked = await AskAsync(f, host, ct); }
            catch (Exception ex) { log.LogWarning("The category filter failed for {Host}: {Error}", host, ex.Message); }
            finally
            {
                _asking.TryRemove(new KeyValuePair<(string, string), Task<bool?>>(key, mine.Task));
                mine.TrySetResult(blocked);
            }
        }
    }

    async Task<bool?> AskAsync(CategoryFilter f, string host, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        DnsWire.Answer answer;
        try { answer = await doh.QueryAsync(f.DohUrl, host, cts.Token); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or FormatException or IOException)
        {
            // Offline, or Cloudflare unreachable: not kept, so the next page asks again. One warning a minute at most.
            var now = time.GetTimestamp();
            if (time.GetElapsedTime(Interlocked.Read(ref _lastWarnTicks), now) > TimeSpan.FromMinutes(1))
            {
                Interlocked.Exchange(ref _lastWarnTicks, now);
                log.LogWarning("The category filter couldn't ask Cloudflare about {Host}: {Error}", host, ex.Message);
            }
            return null;
        }
        var checkedAt = time.GetUtcNow();
        bool blocked = answer.Blocked;
        if (checkedAt - f.Since >= CategoryFilter.Settling) store.PutSiteVerdict(host, f.Version, blocked, checkedAt);
        if (blocked) log.LogInformation("Category filter: {Host} is blocked", host);
        return blocked;
    }

    /// <summary>Of an older filter, or older than a day.</summary>
    public int Prune() => store.PruneSiteVerdicts(filter()?.Version, time.GetUtcNow() - CategoryFilter.KeepAnswers);
}

/// <summary>
/// Whether a site is in Cloudflare's Artificial Intelligence category, as the server knows it. A known answer is kept in
/// agent.db for 24 hours. A site the server is still looking up is asked again next time.
/// </summary>
public sealed class AiSiteChecker(AgentStore store, Func<string, CancellationToken, Task<SiteInfo?>> siteInfo, TimeProvider time)
{
    public const string Version = "ai";

    /// <summary>True: an AI website. False: not, or a name Cloudflare cannot know. Null: not known yet.</summary>
    public async Task<bool?> IsAiAsync(string? site, CancellationToken ct)
    {
        if (DnsWire.CheckableHost(site) is not { } host) return false;
        var now = time.GetUtcNow();
        if (store.SiteVerdict(host, Version, now - CategoryFilter.KeepAnswers) is { } kept) return kept;
        if (await siteInfo(host, ct) is not { State: "known" or "none" } info) return null;
        bool ai = info.Categories.Any(c => c.Id == AiSites.CategoryId);
        store.PutSiteVerdict(host, Version, ai, now);
        return ai;
    }
}
