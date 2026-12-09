using KidsCtrl.Shared;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KidsCtrl.Server.Storage;

namespace KidsCtrl.Server;

/// <summary>
/// Web Push (RFC 8030) with VAPID (RFC 8292) and aes128gcm encryption (RFC 8291): how the server reaches a parent's
/// browser while no KidsCtrl tab is open. Each browser gives a push endpoint and its public keys. The server encrypts each
/// notification for that browser, so the push service cannot read it. vapid-key.pem identifies this server.
/// </summary>
public sealed class WebPush
{
    /// <summary>
    /// Ok: the push service took it. Gone: the subscription can never work again, so it is forgotten. Error: why not, for
    /// the parent and the log.
    /// </summary>
    public sealed record Result(bool Ok, bool Gone, string? Error, TimeSpan Took);

    readonly ECDsa _vapid;
    readonly HttpClient _http;
    readonly TimeSpan _timeout;
    readonly ILogger<WebPush> _log;

    /// <summary>Base64url (uncompressed P-256 point). The page subscribes with it.</summary>
    public string PublicKey { get; }

    public WebPush(ServerOptions options, ILogger<WebPush> log)
    {
        _log = log;
        _timeout = options.PushTimeout;
        _vapid = LoadOrCreateKey(Path.Combine(options.DataDir, "vapid-key.pem"));
        PublicKey = B64Url(PublicPoint(_vapid));
        // Each attempt has its own timeout (SendAsync), and a connection attempt has one of its own.
        _http = options.PushHandler is { } handler
            ? new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    static ECDsa LoadOrCreateKey(string path)
    {
        var key = ECDsa.Create();
        if (File.Exists(path)) { key.ImportFromPem(File.ReadAllText(path)); return key; }
        key.GenerateKey(ECCurve.NamedCurves.nistP256);
        ServerKeys.WriteSecret(path, key.ExportECPrivateKeyPem());
        return key;
    }

    /// <summary>By the endpoint's host, for the list in Settings and messages.</summary>
    public static string ServiceName(string endpoint)
    {
        var host = Uri.TryCreate(endpoint, UriKind.Absolute, out var u) ? u.Host : "";
        return host.EndsWith("googleapis.com") ? "Google (Chrome)" : host.EndsWith("mozilla.com") ? "Mozilla (Firefox)"
            : host.EndsWith("notify.windows.com") ? "Microsoft (Edge)" : host.EndsWith("push.apple.com") ? "Apple (Safari)" : host;
    }

    /// <summary>"Apple's push service", or "The push service at host" for an unknown one.</summary>
    static string Pusher(Uri endpoint) => ServiceName(endpoint.ToString()) is var name && name.IndexOf(' ') is var space and > 0
        ? name[..space] + "'s push service" : $"The push service at {endpoint.Host}";

    /// <summary>
    /// <paramref name="subject"/>: how a push service can reach the sender (mailto: or https:). Uses HTTP/2 where possible,
    /// because Apple's service does not answer another request on an HTTP/1.1 connection after it refused one. A timeout or
    /// broken connection gets one more try on a new connection.
    /// </summary>
    public async Task<Result> SendAsync(PushSubscriptionRow sub, byte[] payload, string subject, int ttlSeconds = 86400, string urgency = "high")
    {
        var started = Stopwatch.GetTimestamp();
        Result Done(bool ok, bool gone, string? error) => new(ok, gone, error, Stopwatch.GetElapsedTime(started));
        Uri endpoint;
        byte[] body;
        try
        {
            endpoint = new Uri(sub.Endpoint);
            if (endpoint.Scheme != Uri.UriSchemeHttps) return Done(false, true, "The subscription's address isn't https, so it was removed. Turn notifications on again in that browser.");
            body = Encrypt(payload, B64UrlDecode(sub.P256dh), B64UrlDecode(sub.Auth));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or UriFormatException)
        {
            return Done(false, true, $"The browser's subscription is damaged ({ex.Message}), so it was removed. Turn notifications on again in that browser.");
        }
        var authorization = VapidHeader(endpoint, subject, DateTimeOffset.UtcNow);
        for (int attempt = 1; ; attempt++)
        {
            using var timeout = new CancellationTokenSource(_timeout);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new ByteArrayContent(body), Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                req.Content.Headers.ContentEncoding.Add("aes128gcm");
                req.Headers.TryAddWithoutValidation("TTL", ttlSeconds.ToString());
                req.Headers.TryAddWithoutValidation("Urgency", urgency);
                req.Headers.TryAddWithoutValidation("Authorization", authorization);
                using var resp = await _http.SendAsync(req, timeout.Token);
                if (resp.IsSuccessStatusCode) return Done(true, false, null);
                var text = (await resp.Content.ReadAsStringAsync(timeout.Token)).Trim();
                var (gone, why) = Refusal(endpoint, resp, text);
                return Done(false, gone, why);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                if (attempt == 1)
                {
                    _log.LogDebug("Push to {Endpoint} failed ({Error}); trying once more", endpoint.Host, ex.Message);
                    continue;
                }
                return Done(false, false, Unreachable(endpoint, ex, _timeout));
            }
        }
    }

    /// <summary>
    /// Why a push service refused, in words a parent can act on, and whether the subscription can never work again. Apple
    /// answers {"reason":"…"}, Mozilla a JSON error, Google plain text, Microsoft an X-WNS-Error-Description header.
    /// </summary>
    static (bool Gone, string Why) Refusal(Uri endpoint, HttpResponseMessage resp, string body)
    {
        var status = (int)resp.StatusCode;
        var reason = ReasonOf(body) ?? (resp.Headers.TryGetValues("X-WNS-Error-Description", out var wns) ? wns.FirstOrDefault() : null);
        var code = $"{status} {reason ?? resp.ReasonPhrase ?? ""}".Trim();
        var who = Pusher(endpoint);
        return (status, reason) switch
        {
            (404 or 410, _) => (true, $"{who} says this subscription no longer exists ({code}), so it was removed. Turn notifications on again in that browser."),
            (400, "BadDeviceToken" or "BadWebPushToken") => (true, $"{who} doesn't know this subscription ({code}), so it was removed. Turn notifications on again in that browser."),
            (401 or 403, "BadJwtToken") => (false, $"{who} refused the server's signed token ({code}). Turn notifications off and on again in that browser. Check that your email is a real address."),
            (401 or 403, _) => (false, $"{who} refused the server's credentials ({code}). Turn notifications off and on again in that browser."),
            (413, _) => (false, $"{who} refused the notification as too large ({code})."),
            (429, _) => (false, $"{who} asks this server to send less often ({code}){RetryAfter(resp)}. Notifications until then are lost."),
            (>= 500, _) => (false, $"{who} had a problem of its own ({code}); the next notification tries again."),
            _ => (false, $"{who} refused the notification ({code})."),
        };
    }

    /// <summary>"reason" (Apple), "message" or "error" (Mozilla) from JSON, else the text itself.</summary>
    static string? ReasonOf(string body)
    {
        if (body.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var name in new[] { "reason", "message", "error" })
                    if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } text)
                        return Short(text);
        }
        catch (JsonException) { }
        return Short(body);
        static string Short(string t) => t.Length > 160 ? t[..160] + "…" : t;
    }

    static string RetryAfter(HttpResponseMessage resp) => resp.Headers.RetryAfter switch
    {
        { Delta: { } d } => $"; it may send again in {(d.TotalMinutes >= 1 ? $"{Math.Ceiling(d.TotalMinutes):0} minutes" : $"{d.TotalSeconds:0} seconds")}",
        { Date: { } t } => $"; it may send again after {t.UtcDateTime:HH:mm} UTC",
        _ => "",
    };

    /// <summary>After the second try.</summary>
    static string Unreachable(Uri endpoint, Exception ex, TimeSpan timeout)
    {
        var who = Pusher(endpoint);
        var host = endpoint.Host;
        if (ex is OperationCanceledException)
            return $"{who} didn't answer in time. If this keeps happening, check that the server can reach {host} over HTTPS.";
        return (ex as HttpRequestException)?.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => $"The server couldn't look up {host}: its DNS isn't answering, or it has no internet access.",
            HttpRequestError.ConnectionError => $"The server couldn't connect to {host} ({ex.Message}): check that it may make outgoing HTTPS connections (port 443).",
            HttpRequestError.SecureConnectionError => $"The secure connection to {host} failed ({ex.InnerException?.Message ?? ex.Message}): something between the server and the internet may be intercepting HTTPS.",
            _ => $"{who} couldn't be reached ({ex.Message}).",
        };
    }

    /// <summary>
    /// "vapid t=&lt;JWT&gt;, k=&lt;public key&gt;": an ES256 JWT for the push service's origin, valid 12 hours, with this server's contact.
    /// </summary>
    public string VapidHeader(Uri endpoint, string subject, DateTimeOffset now)
    {
        var header = B64Url(Encoding.UTF8.GetBytes("""{"typ":"JWT","alg":"ES256"}"""));
        var claims = B64Url(KcJson.SerializeToUtf8Bytes(new VapidClaims(endpoint.GetLeftPart(UriPartial.Authority), now.AddHours(12).ToUnixTimeSeconds(), subject)));
        var signingInput = header + "." + claims;
        // JWS ES256 signatures are the raw r||s (IEEE P1363), which is .NET's default format for ECDsa.
        var signature = _vapid.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256);
        return $"vapid t={signingInput}.{B64Url(signature)}, k={PublicKey}";
    }

    /// <summary>
    /// RFC 8291 encryption (aes128gcm, RFC 8188) in one record, with a fresh ECDH key and salt per message. Tests give both
    /// for the RFC's test vectors.
    /// </summary>
    public static byte[] Encrypt(byte[] plaintext, byte[] uaPublic, byte[] authSecret, ECDiffieHellman? asKey = null, byte[]? salt = null)
    {
        if (uaPublic.Length != 65 || uaPublic[0] != 4) throw new CryptographicException("The browser's key isn't an uncompressed P-256 point.");
        if (authSecret.Length < 16) throw new CryptographicException("The browser's auth secret is too short.");
        using var own = asKey is null ? ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256) : null;
        var key = asKey ?? own!;
        salt ??= RandomNumberGenerator.GetBytes(16);
        var asPublic = PublicPoint(key);
        using var ua = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..65] },
        });
        var shared = key.DeriveRawSecretAgreement(ua.PublicKey);

        // IKM = HKDF(auth_secret, ecdh_secret, "WebPush: info" || 0x00 || ua_public || as_public, 32)
        var keyInfo = Concat(Encoding.ASCII.GetBytes("WebPush: info\0"), uaPublic, asPublic);
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, authSecret, keyInfo);
        // CEK and nonce from the salt (RFC 8188).
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

        // One record: the plaintext, then the last-record delimiter 0x02 (no padding).
        var record = Concat(plaintext, [2]);
        var cipher = new byte[record.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(cek, 16)) gcm.Encrypt(nonce, record, cipher, tag);

        // Header: salt(16) || record size(4, big endian) || key id length(1) || key id (the sender's public key).
        var recordSize = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(recordSize, 4096);
        var headerBytes = Concat(salt, recordSize, [(byte)asPublic.Length], asPublic);
        return Concat(headerBytes, cipher, tag);
    }

    static byte[] PublicPoint(ECAlgorithm key)
    {
        var p = key.ExportParameters(false);
        return Concat([4], p.Q.X!, p.Q.Y!);
    }

    static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        int i = 0;
        foreach (var p in parts) { p.CopyTo(result, i); i += p.Length; }
        return result;
    }

    public static string B64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] B64UrlDecode(string s)
    {
        s = s.Trim().Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}

/// <summary>The VAPID JWT's claims: the push service's origin, the expiry (Unix seconds) and the contact.</summary>
sealed record VapidClaims(string Aud, long Exp, string Sub);
