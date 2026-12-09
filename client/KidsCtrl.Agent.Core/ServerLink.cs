using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Core;

/// <summary>The server refused, for example 401 (the PC was removed) or 426 (this agent is too old).</summary>
public sealed class ServerRejectedException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <param name="Detail">For the log: what the PC saw, for example the certificate the server presented.</param>
public sealed class PairingException(string message, string? detail = null) : Exception(message)
{
    public string? Detail { get; } = detail;
}

/// <summary>
/// HTTPS and WebSocket connection to the server. When pairing pinned the server's key, only that key is accepted (name and
/// chain are ignored, so self-signed certificates work). Otherwise normal certificate validation applies.
/// </summary>
public sealed class ServerLink : IDisposable
{
    readonly Registration _reg;
    readonly HttpClient _http;
    readonly string _agentVersion;
    readonly RemoteCertificateValidationCallback _validator;

    /// <summary>From the last connection that checked one. Null once one is accepted.</summary>
    public string? CertificateProblem { get; private set; }

    public ServerLink(Registration reg, string agentVersion)
    {
        _reg = reg;
        _agentVersion = agentVersion;
        _validator = Validator(reg.ServerKeyPin, problem => CertificateProblem = problem);
        _http = new HttpClient(CreateHandler(_validator)) { BaseAddress = new Uri(reg.ServerUrl), Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reg.Token);
        AddCommonHeaders(_http.DefaultRequestHeaders, agentVersion);
    }

    /// <summary>
    /// One line for the log and the PC's status: the message and its causes, and for a refused certificate, why and which
    /// one (.NET only says "see inner exception").
    /// </summary>
    public string Explain(Exception ex)
    {
        var text = Describe(ex);
        return CertificateProblem is { } problem && IsCertificateFailure(ex) ? $"{text} ({problem})" : text;
    }

    /// <summary>Null when it failed for another reason.</summary>
    public string? CertificateProblemOf(Exception ex) => IsCertificateFailure(ex) ? CertificateProblem : null;

    static bool IsCertificateFailure(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is System.Security.Authentication.AuthenticationException) return true;
        return false;
    }

    /// <summary>"Outer: inner: innermost", without .NET's "see inner exception" pointers and repeats.</summary>
    public static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e != null; e = e.InnerException)
        {
            var m = e.Message.Replace(", see inner exception", "").Replace(" See the inner exception for details.", "").Trim().TrimEnd('.');
            if (m.Length > 0 && !parts.Contains(m)) parts.Add(m);
        }
        return string.Join(": ", parts);
    }

    public void Dispose() => _http.Dispose();

    static void AddCommonHeaders(HttpRequestHeaders h, string agentVersion)
    {
        h.Add(ApiVersion.Header, ApiVersion.Current);
        h.Add(ApiVersion.AgentVersionHeader, agentVersion);
        h.UserAgent.Add(new ProductInfoHeaderValue("kidsctrl-agent", agentVersion));
    }

    static SocketsHttpHandler CreateHandler(RemoteCertificateValidationCallback validator) => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = validator },
    };

    /// <summary>
    /// After pairing: the pinned key, or without a pin Windows' normal checks. <paramref name="refused"/> hears why a
    /// certificate was refused, and null when one is accepted.
    /// </summary>
    public static RemoteCertificateValidationCallback Validator(string? pin, Action<string?>? refused = null) => (_, cert, chain, errors) =>
    {
        bool ok;
        if (pin is null) ok = errors == SslPolicyErrors.None;
        else if (cert is null) ok = false;
        else
        {
            var actual = Pairing.KeyHash(cert as X509Certificate2 ?? new X509Certificate2(cert));
            byte[] expected;
            try { expected = Convert.FromBase64String(pin); } catch (FormatException) { expected = []; }
            ok = CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        refused?.Invoke(ok ? null : "the server's certificate was refused: " + WhatsWrong(cert, chain, errors, pin));
        return ok;
    };

    /// <summary>
    /// One line for the log, for example "Windows doesn't trust it (UntrustedRoot); .... Certificate: CN=..., issued by
    /// CN=..., valid 2026-01-01 to 2026-04-01, key AB:CD:…".
    /// </summary>
    public static string WhatsWrong(X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors, string? pin)
    {
        if (cert is null) return "the server presented no certificate";
        var c = cert as X509Certificate2 ?? new X509Certificate2(cert);
        var key = Pairing.KeyHash(c);
        var why = new List<string>();
        if (pin is not null)
        {
            byte[] pinned;
            try { pinned = Convert.FromBase64String(pin); } catch (FormatException) { pinned = []; }
            why.Add($"its key ({Short(key)}) isn't the one this PC pinned when it was paired ({(pinned.Length > 0 ? Short(pinned) : "unreadable")}); " +
                    "if the server moved behind a proxy such as Cloudflare, or got a new key, pair this PC again");
        }
        else
        {
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            {
                var names = c.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(e => e.EnumerateDnsNames()).Take(5).ToList();
                why.Add("it isn't for this server's name" + (names.Count > 0 ? $" (it names {string.Join(", ", names)})" : ""));
            }
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
            {
                var status = chain?.ChainStatus.Select(s => s.Status).Where(s => s != X509ChainStatusFlags.NoError).Distinct().ToList() ?? [];
                why.Add("Windows doesn't trust it" + (status.Count > 0 ? $" ({string.Join(", ", status)})" : "") +
                        "; an antivirus or network that inspects HTTPS, a wrong clock, or a self-signed certificate can cause this");
            }
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) why.Add("no certificate came");
            if (why.Count == 0) why.Add("Windows reported no problem");
        }
        return $"{string.Join("; ", why)}. Certificate: {c.Subject}, issued by {c.Issuer}, " +
               $"valid {c.NotBefore.ToUniversalTime():yyyy-MM-dd} to {c.NotAfter.ToUniversalTime():yyyy-MM-dd}, key {Short(key)}";
    }

    /// <summary>Enough to tell two keys apart in a log line.</summary>
    static string Short(byte[] keyHash) => Pairing.Fingerprint(keyHash[..Math.Min(8, keyHash.Length)]) + "…";

    static async Task Check(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NotModified) return;
        string detail = "";
        try
        {
            var problem = await resp.Content.ReadFromJsonAsync<ProblemBody>(KcJson.Options, ct);
            detail = problem?.Detail ?? problem?.Title ?? "";
        }
        catch { }
        throw new ServerRejectedException((int)resp.StatusCode, $"Server answered {(int)resp.StatusCode}: {detail}".TrimEnd(' ', ':'));
    }

    internal sealed class ProblemBody
    {
        public string? Title { get; set; }
        public string? Detail { get; set; }
    }

    // ------------------------------------------------------------------ pairing

    /// <param name="Certificate">Subject, issuer and expiry, for the log.</param>
    public sealed record EnrollResult(Registration Registration, bool PublicCertificate, string? Certificate = null);

    /// <summary>
    /// Before the code is sent, the server must prove that it knows the code for the exact key it presented over TLS
    /// (see <see cref="Pairing"/>). That key is then pinned, unless the certificate is publicly trusted.
    /// </summary>
    public static async Task<EnrollResult> EnrollAsync(string serverUrl, string code, EnrollRequest info, string agentVersion, CancellationToken ct = default)
    {
        if (!Pairing.LooksLikeCode(code)) throw new PairingException("The pairing code should have 12 letters and digits, like ABCD-EFGH-JKMN.");
        var baseUri = NormalizeServerUrl(serverUrl);

        var trust = new PairingTrust();
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, cert, chain, errors) => trust.Validate(cert, chain, errors) },
        };
        using var http = new HttpClient(handler) { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(30) };
        AddCommonHeaders(http.DefaultRequestHeaders, agentVersion);

        var nonce = RandomNumberGenerator.GetBytes(32);
        HttpResponseMessage proofResp;
        try
        {
            proofResp = await http.PostAsJsonAsync(ApiVersion.Prefix + "/enroll/proof", new EnrollProofRequest { Nonce = Convert.ToBase64String(nonce) }, KcJson.Options, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new PairingException($"Could not reach {baseUri}: {Describe(ex)}", trust.Refusal);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // A timeout, for example a firewall that drops the connection instead of refusing it.
            throw new PairingException($"Could not reach {baseUri}: it did not answer. Check the address and port, and that the server is running.");
        }
        await Check(proofResp, ct);
        var proof = await proofResp.Content.ReadFromJsonAsync<EnrollProofResponse>(KcJson.Options, ct)
                    ?? throw new PairingException("The server sent an empty answer.");
        if (trust.SeenKeyHash is not byte[] keyHash) throw new PairingException("The server did not present a certificate.");
        bool publiclyTrusted = trust.SeenPubliclyTrusted;

        var expected = Pairing.Proof(code, keyHash, nonce);
        bool proven = proof.Proofs.Any(p =>
        {
            try { return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(p), expected); }
            catch (FormatException) { return false; }
        });
        if (!proven && !publiclyTrusted)
            throw new PairingException("The server could not prove it issued this pairing code. Check the server address and the code " +
                                       "(codes expire after an hour). If both are right, something between this PC and the server intercepted the connection.",
                                       trust.SeenProblem is { } seen ? "The server's certificate isn't publicly trusted: " + seen : null);

        // From here on, only the server just checked is accepted, also on a new connection: the proven key, or without a
        // proof, a publicly trusted certificate.
        if (proven) trust.LockToKey(keyHash); else trust.LockToPublicTrust();

        // The proof binds the key we saw to the code, so sending the code is safe now.
        HttpResponseMessage resp;
        try
        {
            resp = await http.PostAsJsonAsync(ApiVersion.Prefix + "/enroll", new EnrollRequest
            {
                Code = code, DeviceName = info.DeviceName, AgentVersion = agentVersion, Os = info.Os,
                Users = info.Users, InstallYouTubeExtension = info.InstallYouTubeExtension, InstallFirefox = info.InstallFirefox,
            }, KcJson.Options, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new PairingException($"Lost {baseUri} while pairing: {Describe(ex)}", trust.Refusal);
        }
        if (resp.StatusCode == HttpStatusCode.Forbidden)
            throw new PairingException("The server did not accept the pairing code. Codes work once and expire after an hour; create a new one on the parent page.");
        await Check(resp, ct);
        var enrolled = await resp.Content.ReadFromJsonAsync<EnrollResponse>(KcJson.Options, ct)
                       ?? throw new PairingException("The server sent an empty answer.");

        return new EnrollResult(new Registration
        {
            DeviceId = enrolled.DeviceId,
            DeviceName = info.DeviceName,
            ServerUrl = baseUri.ToString(),
            // Pin the key when the certificate alone cannot be trusted (self-signed). This is what the proof established.
            ServerKeyPin = publiclyTrusted ? null : Convert.ToBase64String(keyHash),
            Token = enrolled.Token,
            PolicyPublicKey = enrolled.PolicyPublicKey,
            PolicyKeyId = enrolled.PolicyKeyId,
            RegisteredAt = DateTimeOffset.UtcNow,
        }, publiclyTrusted, trust.SeenCertificate);
    }

    /// <summary>
    /// During pairing every certificate is accepted and noted at first, because nothing secret goes out until the server
    /// proves it knows the code for its key. Then the rule is locked, so that a new connection cannot reach another server.
    /// </summary>
    public sealed class PairingTrust
    {
        readonly object _lock = new();
        byte[]? _lockedKey;
        bool _lockedToPublicTrust;

    /// <summary>Seen before the rule was locked.</summary>
        public byte[]? SeenKeyHash { get; private set; }
    /// <summary>Valid chain and name.</summary>
        public bool SeenPubliclyTrusted { get; private set; }
    /// <summary>Why it is not publicly trusted, and which it was (null when it is). For the log.</summary>
        public string? SeenProblem { get; private set; }
    /// <summary>Why a certificate was refused after the rule was locked. For the log.</summary>
        public string? Refusal { get; private set; }
    /// <summary>Subject, issuer and expiry, for the log.</summary>
        public string? SeenCertificate { get; private set; }

        public bool Validate(X509Certificate? cert, SslPolicyErrors errors) => Validate(cert, null, errors);

        public bool Validate(X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
        {
            if (cert is null) return false;
            var c = cert as X509Certificate2 ?? new X509Certificate2(cert);
            var hash = Pairing.KeyHash(c);
            lock (_lock)
            {
                bool ok;
                if (_lockedKey != null) ok = CryptographicOperations.FixedTimeEquals(hash, _lockedKey);
                else if (_lockedToPublicTrust) ok = errors == SslPolicyErrors.None;
                else
                {
                    SeenKeyHash = hash;
                    SeenPubliclyTrusted = errors == SslPolicyErrors.None;
                    SeenProblem = SeenPubliclyTrusted ? null : WhatsWrong(c, chain, errors, null);
                    SeenCertificate = $"{c.Subject}, issued by {c.Issuer}, valid until {c.NotAfter.ToUniversalTime():yyyy-MM-dd}";
                    return true; // judged by the pairing proof before anything secret is sent
                }
                if (!ok) Refusal = "the server's certificate was refused: " + WhatsWrong(c, chain, errors, _lockedKey is { } k ? Convert.ToBase64String(k) : null);
                return ok;
            }
        }

        public void LockToKey(byte[] keyHash) { lock (_lock) _lockedKey = keyHash.ToArray(); }

        public void LockToPublicTrust() { lock (_lock) _lockedToPublicTrust = true; }
    }

    /// <summary>"server:8443" or "https://server:8443/" → "https://server:8443/". Plain http is refused.</summary>
    public static Uri NormalizeServerUrl(string url)
    {
        url = url.Trim();
        if (!url.Contains("://", StringComparison.Ordinal)) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host))
            throw new PairingException($"'{url}' is not a server address. Use the form server-name:8443 or https://server-name:8443/.");
        return new UriBuilder(uri) { Path = "/", Query = "", Fragment = "" }.Uri;
    }

    // ------------------------------------------------------------------ REST

    /// <summary>Null if it is still <paramref name="knownRevision"/>.</summary>
    public async Task<SignedPolicy?> GetPolicyAsync(long knownRevision, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, ApiVersion.Prefix + "/agent/policy");
        if (knownRevision > 0) req.Headers.TryAddWithoutValidation("If-None-Match", $"\"rev-{knownRevision}\"");
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotModified) return null;
        await Check(resp, ct);
        return await resp.Content.ReadFromJsonAsync<SignedPolicy>(KcJson.Options, ct);
    }

    /// <summary>Into a new file. Returns its SHA-256 (hex).</summary>
    public async Task<string> DownloadAsync(string url, string path, CancellationToken ct)
    {
        // The 60 s timeout covers only the start of the answer. The file itself takes as long as it takes (ct limits it).
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        await Check(resp, ct);
        await using var from = await resp.Content.ReadAsStreamAsync(ct);
        await using var to = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        int n;
        while ((n = await from.ReadAsync(buffer, ct)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            await to.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public async Task PutInventoryAsync(InventoryReport report, CancellationToken ct)
    {
        using var resp = await _http.PutAsJsonAsync(ApiVersion.Prefix + "/agent/inventory", report, KcJson.Options, ct);
        await Check(resp, ct);
    }

    public async Task<InstallAccepted> PostInstallAsync(InstallReport report, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync(ApiVersion.Prefix + "/agent/installs", report, KcJson.Options, ct);
        await Check(resp, ct);
        return await resp.Content.ReadFromJsonAsync<InstallAccepted>(KcJson.Options, ct) ?? new InstallAccepted();
    }

    public async Task PostLogsAsync(LogBatch batch, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync(ApiVersion.Prefix + "/agent/logs", batch, KcJson.Options, ct);
        await Check(resp, ct);
    }

    /// <summary>A zip of the PC's own log files, when the server asked for them (<see cref="WsMessage.SendLogFiles"/>).</summary>
    public async Task PostLogFilesAsync(byte[] zip, CancellationToken ct)
    {
        using var content = new ByteArrayContent(zip);
        content.Headers.ContentType = new("application/zip");
        using var resp = await _http.PostAsync(ApiVersion.Prefix + "/agent/log-files", content, ct);
        await Check(resp, ct);
    }

    public async Task<EventBatchResult?> PostEventsAsync(EventBatch batch, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync(ApiVersion.Prefix + "/agent/events", batch, KcJson.Options, ct);
        await Check(resp, ct);
        return await resp.Content.ReadFromJsonAsync<EventBatchResult>(KcJson.Options, ct);
    }

    public async Task<RequestState> PostRequestAsync(UnblockRequest request, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync(ApiVersion.Prefix + "/agent/requests", request, KcJson.Options, ct);
        await Check(resp, ct);
        return await resp.Content.ReadFromJsonAsync<RequestState>(KcJson.Options, ct) ?? throw new HttpRequestException("empty answer");
    }

    public async Task<RequestState?> GetRequestAsync(string id, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(ApiVersion.Prefix + "/agent/requests/" + Uri.EscapeDataString(id), ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        await Check(resp, ct);
        return await resp.Content.ReadFromJsonAsync<RequestState>(KcJson.Options, ct);
    }

    /// <summary>Null from a server without it (404).</summary>
    public async Task<SiteInfo?> GetSiteInfoAsync(string host, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(ApiVersion.Prefix + "/agent/sites/" + Uri.EscapeDataString(host), ct);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return null;
        await Check(resp, ct);
        return await resp.Content.ReadFromJsonAsync<SiteInfo>(KcJson.Options, ct);
    }

    /// <summary>A one-time sign-in code for the chat page, for one account on this PC.</summary>
    public async Task<string> PostChatLinkAsync(ChatLinkRequest body, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync(ApiVersion.Prefix + "/agent/chat-link", body, KcJson.Options, ct);
        await Check(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<ChatLinkResponse>(KcJson.Options, ct))?.Code ?? "";
    }

    public async Task PutUsageAsync(UsageReport report, CancellationToken ct)
    {
        using var resp = await _http.PutAsJsonAsync(ApiVersion.Prefix + "/agent/usage", report, KcJson.Options, ct);
        await Check(resp, ct);
    }

    /// <summary>Returns the policy revision that carries it.</summary>
    public async Task<long> PutOffAsync(PcTurnOff off, CancellationToken ct)
    {
        using var resp = await _http.PutAsJsonAsync(ApiVersion.Prefix + "/agent/off", off, KcJson.Options, ct);
        await Check(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<RevisionChange>(KcJson.Options, ct))?.Revision ?? 0;
    }

    public async Task PutStatusAsync(AgentStatus status, CancellationToken ct)
    {
        using var resp = await _http.PutAsJsonAsync(ApiVersion.Prefix + "/agent/status", status, KcJson.Options, ct);
        await Check(resp, ct);
    }

    // ------------------------------------------------------------------ WebSocket

    public async Task<ClientWebSocket> ConnectSocketAsync(CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        ws.Options.RemoteCertificateValidationCallback = _validator;
        ws.Options.SetRequestHeader("Authorization", "Bearer " + _reg.Token);
        ws.Options.SetRequestHeader(ApiVersion.Header, ApiVersion.Current);
        ws.Options.SetRequestHeader(ApiVersion.AgentVersionHeader, _agentVersion);
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        var b = new UriBuilder(new Uri(new Uri(_reg.ServerUrl), ApiVersion.Prefix + "/agent/ws")) { Scheme = "wss" };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await ws.ConnectAsync(b.Uri, timeout.Token);
            return ws;
        }
        catch (WebSocketException) when (ws.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.UpgradeRequired)
        {
            var status = (int)ws.HttpStatusCode;
            ws.Dispose();
            throw new ServerRejectedException(status, status == 401 ? "The server doesn't know this PC's token." : "This agent is too old for the server.");
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }
}
