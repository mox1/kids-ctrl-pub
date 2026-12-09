using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KidsCtrl.Server;

/// <summary>
/// For the parent's YouTube tiles. Status: found, missing (YouTube says it does not exist) or unreachable (no answer, or
/// one KidsCtrl cannot read).
/// </summary>
public sealed record YouTubeItemView(string Status, string? Title = null, string? Channel = null, string? Picture = null, string? Id = null, string? Handle = null);

/// <summary>
/// Looks up videos and channels on YouTube's public pages, without an API key: oEmbed for a video, the channel's page for
/// a channel. Only the parent's page asks. Answers are kept a day.
/// </summary>
public sealed partial class YouTubeInfo
{
    public const string Found = "found", Missing = "missing", Unreachable = "unreachable";
    /// <summary>The parent page's Content-Security-Policy allows exactly these.</summary>
    public static readonly string[] PictureHosts = ["i.ytimg.com", "yt3.ggpht.com", "yt3.googleusercontent.com"];
    static readonly TimeSpan Keep = TimeSpan.FromDays(1);
    readonly HttpClient _http;
    readonly TimeProvider _time;
    readonly ILogger<YouTubeInfo> _log;
    readonly ConcurrentDictionary<string, (DateTimeOffset At, YouTubeItemView View)> _cache = new();
    readonly SemaphoreSlim _gate = new(4); // a long list asks for every tile at once: a few at a time is kinder to YouTube

    public YouTubeInfo(ServerOptions options, ILogger<YouTubeInfo> log)
    {
        _http = options.YouTubeHandler is { } handler ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient(new SocketsHttpHandler { UseCookies = false, AutomaticDecompression = DecompressionMethods.All });
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        _http.DefaultRequestHeaders.Add("Cookie", "SOCS=CAI"); // skips the cookie-consent page YouTube shows in Europe
        _time = options.Time;
        _log = log;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")] public static partial Regex VideoId();
    /// <summary>Its ID (UC…) or its @handle.</summary>
    [GeneratedRegex(@"^(UC[A-Za-z0-9_-]{22}|@[^\s/?#%\\]{1,100})$")] public static partial Regex ChannelKey();

    public Task<YouTubeItemView> VideoAsync(string id, CancellationToken ct) => CachedAsync("v:" + id, async () =>
    {
        using var r = await _http.GetAsync("https://www.youtube.com/oembed?format=json&url=" + Uri.EscapeDataString("https://www.youtube.com/watch?v=" + id), ct);
        if (r.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound) return new(Missing);
        var picture = $"https://i.ytimg.com/vi/{id}/mqdefault.jpg";
        // Private, or not embeddable: the video exists, but oEmbed says nothing more.
        if (r.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new(Found, Picture: picture, Id: id);
        if (!r.IsSuccessStatusCode) return new(Unreachable);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        var author = Text(doc.RootElement, "author_url");
        var handle = author is null ? null : Regex.Match(author, @"youtube\.com/(@[^/?]+)") is { Success: true } m ? Uri.UnescapeDataString(m.Groups[1].Value) : null;
        return new(Found, Text(doc.RootElement, "title"), Text(doc.RootElement, "author_name"), picture, id, handle);
    }, ct);

    public Task<YouTubeItemView> ChannelAsync(string key, CancellationToken ct) => CachedAsync("c:" + key.ToLowerInvariant(), async () =>
    {
        var path = key.StartsWith('@') ? "@" + Uri.EscapeDataString(key[1..]) : "channel/" + key;
        using var r = await _http.GetAsync("https://www.youtube.com/" + path, ct);
        if (r.StatusCode == HttpStatusCode.NotFound) return new(Missing);
        if (!r.IsSuccessStatusCode) return new(Unreachable);
        return ParseChannel(await r.Content.ReadAsStringAsync(ct));
    }, ct);

    /// <summary>Name and picture from the og: tags, ID and @handle from the page's data.</summary>
    public static YouTubeItemView ParseChannel(string html)
    {
        var title = Meta(html, "og:title");
        // An unknown channel ID still answers 200, with an error alert in the page's data and no og: tags.
        if (title is null) return new(html.Contains("\"alertRenderer\":{\"type\":\"ERROR\"") ? Missing : Unreachable);
        var id = Group(html, @"<link rel=""canonical"" href=""https://www\.youtube\.com/channel/(UC[\w-]{22})""") ?? Group(html, @"""externalId"":""(UC[\w-]{22})""");
        var handle = Group(html, @"""vanityChannelUrl"":""https?://www\.youtube\.com/(@[^""/?]+)""");
        var picture = Meta(html, "og:image");
        if (picture is not null && !(Uri.TryCreate(picture, UriKind.Absolute, out var u) && u.Scheme == "https" && PictureHosts.Contains(u.Host))) picture = null;
        // The page's picture is 900 px. The same address serves any size.
        if (picture is not null) picture = Regex.Replace(picture, @"=s\d+-", "=s176-");
        return new(Found, title, Picture: picture, Id: id, Handle: handle is null ? null : Uri.UnescapeDataString(handle));
    }

    async Task<YouTubeItemView> CachedAsync(string key, Func<Task<YouTubeItemView>> lookup, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(key, out var hit) && now - hit.At < Keep) return hit.View;
        await _gate.WaitAsync(ct);
        YouTubeItemView view;
        try { view = await lookup(); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.LogWarning("YouTube lookup of {Key} failed: {Reason}", key, ex.Message);
            return new(Unreachable);
        }
        finally { _gate.Release(); }
        if (view.Status == Unreachable) { _log.LogWarning("YouTube lookup of {Key}: no answer KidsCtrl can read", key); return view; }
        if (_cache.Count >= 5000) _cache.Clear(); // shortcut: drops every answer at once; fine while lists are a few dozen entries
        _cache[key] = (now, view);
        return view;
    }

    static string? Meta(string html, string property) =>
        Group(html, $@"<meta property=""{Regex.Escape(property)}"" content=""([^""]*)""") is { } v ? WebUtility.HtmlDecode(v) : null;

    static string? Group(string s, string pattern) => Regex.Match(s, pattern) is { Success: true } m ? m.Groups[1].Value : null;

    static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
