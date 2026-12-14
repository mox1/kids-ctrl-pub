using System.Net;
using System.Net.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

public sealed class ServerOptions
{
    /// <summary>For server.db, keys and certificates. Created with owner-only permissions.</summary>
    public string DataDir { get; set; } = "/var/lib/kidsctrl";
    public int Port { get; set; } = 8443;
    /// <summary>Listen on 127.0.0.1 only (tests).</summary>
    public bool LoopbackOnly { get; set; }
    /// <summary>A PEM certificate chain to use instead of the server's own, for example Let's Encrypt's fullchain.pem.</summary>
    public string? CertPath { get; set; }
    public string? KeyPath { get; set; }
    /// <summary>The client downloads (KidsCtrl-Setup.exe, the extension). Default: "downloads" next to the server.</summary>
    public string? DownloadsDir { get; set; }
    /// <summary>Reverse proxies (--proxy) whose visitor address is believed (see <see cref="Proxies"/>).</summary>
    public List<System.Net.IPNetwork> Proxies { get; } = new();
    /// <summary>--log: the log as a file too, besides the console.</summary>
    public FileLog? LogFile { get; set; }
    public TimeProvider Time { get; set; } = TimeProvider.System;
    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Tests: a fake Cloudflare API (null = the real one).</summary>
    public HttpMessageHandler? CloudflareHandler { get; set; }
    /// <summary>Tests: fake YouTube pages (null = the real ones).</summary>
    public HttpMessageHandler? YouTubeHandler { get; set; }
    /// <summary>Tests: a fake OpenRouter API (null = the real one).</summary>
    public HttpMessageHandler? OpenRouterHandler { get; set; }
    /// <summary>
    /// --use-hash-to-enrich-pgrm-data: the PCs hash their program files (SHA-1) for AI categorizing. Off by default.
    /// </summary>
    public bool UseHashToEnrichPgrmData { get; set; }
    /// <summary>
    /// --code-lab: the server that runs the children's programs, with its token as the password
    /// (http://kidsctrl:&lt;token&gt;@&lt;host&gt;:8000). Null: Run tells the child to ask a parent.
    /// </summary>
    public Uri? CodeLabUrl { get; set; }
    /// <summary>
    /// How long a Code Lab sandbox can live, waits for the child's typing included. kc-run.py stops the program after 10 s
    /// of running.
    /// </summary>
    public TimeSpan CodeRunLimit { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>
    /// --diag-api-key: the key that diag.kidsctrl.com checks before it emails a bug report on (<see cref="Diagnostics"/>).
    /// Null: Help › Report a problem points to GitHub's issues.
    /// </summary>
    public string? DiagApiKey { get; set; }
    /// <summary>Tests: a fake diag.kidsctrl.com (null = the real one).</summary>
    public HttpMessageHandler? DiagHandler { get; set; }
    /// <summary>--zoho-api-key: a ZeptoMail Send Mail token. With <see cref="PublicUrl"/>, KidsCtrl sends email (<see cref="Mail"/>).</summary>
    public string? ZohoApiKey { get; set; }
    /// <summary>--public-url: the address parents open, for example https://kids.example.com/. The links in emails start with it.</summary>
    public Uri? PublicUrl { get; set; }
    /// <summary>Tests: a fake ZeptoMail (null = the real one).</summary>
    public HttpMessageHandler? MailHandler { get; set; }
    /// <summary>Tests: a fake Code Lab server (null = <see cref="CodeLabUrl"/>).</summary>
    public HttpMessageHandler? CodeLabHandler { get; set; }
    /// <summary>A push that times out is tried once more.</summary>
    public TimeSpan PushTimeout { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Tests: fake push services (null = the real ones).</summary>
    public HttpMessageHandler? PushHandler { get; set; }
}

/// <summary>
/// The server's keys, in the data folder with owner-only permissions:
///   policy-key.pem             ECDSA P-256 key that signs every policy (agents get the public half at pairing)
///   tls-cert.pem, tls-key.pem  the server's own HTTPS certificate, issued by its own certificate authority
///   ca-cert.pem, ca-key.pem    that certificate authority (see <see cref="LocalCa"/>)
///   uploaded-tls.pem           a certificate, chain and key that a parent pasted into Settings
///
/// One HTTPS certificate serves every connection: --cert's, else the pasted one, else the server's own. A pasted
/// certificate replaces the server's own files. Removing it makes a new one with a new key. Either way, PCs that pinned
/// the old key directly must be paired again.
/// </summary>
public sealed class ServerKeys
{
    /// <summary>Certificate, chain and key in one file, so that a change is one atomic rename.</summary>
    public const string UploadedFile = "uploaded-tls.pem";

    readonly ServerOptions _options;
    readonly object _lock = new();
    X509Certificate2 _tls;
    SslStreamCertificateContext _tlsContext;
    volatile PemCertificate? _uploaded;
    DateTime _nextUploadedExpiryWarning;
    DateTime _tlsLoadedMtime;
    DateTime _nextReloadCheck;
    DateTime _failedMtime;
    DateTime _nextExpiryWarning;

    /// <summary>For certificate reloads, failed reloads and an expiry warning. Set once logging is up.</summary>
    public ILogger? Log { get; set; }

    public ECDsa PolicyKey { get; }
    public string PolicyKeyId { get; }
    public string PolicyPublicKey { get; }
    /// <summary>The certificate is the server's own, not --cert's or a pasted one.</summary>
    public bool SelfSigned => _options.CertPath is null && _uploaded is null;
    public LocalCa? Ca { get; private set; }
    /// <summary>SHA-256 fingerprint, for checking the authority when a device trusts it.</summary>
    public string? CaFingerprint => Ca?.Fingerprint;
    string? _hostSetting;

    ServerKeys(ServerOptions options, ECDsa policyKey, (X509Certificate2 Certificate, SslStreamCertificateContext Context) tls)
    {
        _options = options;
        PolicyKey = policyKey;
        PolicyKeyId = PolicySigning.KeyId(policyKey);
        PolicyPublicKey = PolicySigning.PublicKeyBase64(policyKey);
        (_tls, _tlsContext) = tls;
        _tlsLoadedMtime = options.CertPath is null ? default : File.GetLastWriteTimeUtc(options.CertPath);
    }

    /// <summary>Without a chain: PCs pin its key, and browsers trust its authority directly.</summary>
    static (X509Certificate2, SslStreamCertificateContext) Own(X509Certificate2 cert) => (cert, SslStreamCertificateContext.Create(cert, null, offline: true));

    public static ServerKeys Load(ServerOptions o)
    {
        if (o.CertPath is null && o.KeyPath is not null) throw new ArgumentException("--key goes with --cert: pass the certificate as well.");
        Directory.CreateDirectory(o.DataDir);
        SecureDirectory(o.DataDir);
        var policyKey = LoadOrCreatePolicyKey(Path.Combine(o.DataDir, "policy-key.pem"));
        if (o.CertPath is not null) return new ServerKeys(o, policyKey, LoadPem(o.CertPath, o.KeyPath));
        if (ReadUploaded(o.DataDir, out var uploadError) is { } uploaded)
            // The server's own files can still be there if the server stopped between saving the pasted certificate and
            // deleting them, or if the pasted one could not be read at an earlier start.
            return new ServerKeys(o, policyKey, (uploaded.Certificate, uploaded.Context)) { _uploaded = uploaded, DeletedOwnAtStart = DeleteOwn(o.DataDir, null) };
        var keys = new ServerKeys(o, policyKey, Own(LoadOrCreateSelfSigned(o.DataDir))) { UploadedLoadError = uploadError };
        keys.Ca = LocalCa.LoadOrCreate(o.DataDir);
        keys.UpdateNames(null);
        return keys;
    }

    /// <summary>
    /// The server's own certificate covers this machine's name, the server name from Settings, localhost and its
    /// addresses. It is issued again (same key, so paired PCs keep trusting it) when a name is missing or it expires
    /// within 30 days. A name the certificate authority does not cover makes a new authority.
    /// </summary>
    public void UpdateNames(string? hostSetting)
    {
        lock (_lock)
        {
            _hostSetting = hostSetting;
            if (Ca is null) return;   // --cert, or a pasted certificate replaced the server's own
            var (dns, ips) = LocalCa.Names(hostSetting);
            if (!Ca.Covers(dns, ips)) Ca = LocalCa.Create(_options.DataDir, dns, ips);
            if (LocalCa.NeedsReissue(_tls, Ca, dns, ips))
                (_tls, _tlsContext) = Own(Ca.Issue(_options.DataDir, dns, ips));
            _nextReloadCheck = DateTime.UtcNow.AddHours(1);
        }
    }

    /// <summary>
    /// A configured certificate is reloaded when its file changes (for example a Let's Encrypt renewal), without a restart.
    /// </summary>
    public X509Certificate2 TlsCertificate
    {
        get
        {
            if (_options.CertPath is null)
            {
                if (_uploaded is { } uploaded) WarnIfUploadedRunsOut(uploaded);
                // The server's own certificate: issued again before it expires (checked hourly).
                else if (DateTime.UtcNow >= _nextReloadCheck) UpdateNames(_hostSetting);
                return _tls;
            }
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                if (now < _nextReloadCheck) return _tls;
                _nextReloadCheck = now.AddMinutes(1);
                var mtime = default(DateTime);
                try
                {
                    mtime = File.GetLastWriteTimeUtc(_options.CertPath);
                    if (mtime != _tlsLoadedMtime && mtime != _failedMtime)
                    {
                        (_tls, _tlsContext) = LoadPem(_options.CertPath, _options.KeyPath);
                        _tlsLoadedMtime = mtime;
                        Log?.LogInformation("Loaded the renewed HTTPS certificate {Path}: {Subject}, issued by {Issuer}, valid until {NotAfter:yyyy-MM-dd}",
                            _options.CertPath, _tls.Subject, _tls.Issuer, _tls.NotAfter.ToUniversalTime());
                    }
                }
                catch (Exception ex)
                {
                    // Keep the previous certificate. Say so once per version of the file (for example a half-written renewal).
                    _failedMtime = mtime;
                    Log?.LogWarning("Could not load the HTTPS certificate {Path} after it changed ({Error}); still serving the previous one, valid until {NotAfter:yyyy-MM-dd}",
                        _options.CertPath, ex.Message, _tls.NotAfter.ToUniversalTime());
                }
                if (now >= _nextExpiryWarning && _tls.NotAfter.ToUniversalTime() < now.AddDays(14))
                {
                    _nextExpiryWarning = now.AddDays(1);
                    Log?.LogWarning("The HTTPS certificate {Path} runs out on {NotAfter:yyyy-MM-dd HH:mm} UTC: renew it (the server picks up the new file by itself)",
                        _options.CertPath, _tls.NotAfter.ToUniversalTime());
                }
                return _tls;
            }
        }
    }

    /// <summary>What pairing proofs are bound to and agents pin.</summary>
    public byte[] TlsKeyHash => Pairing.KeyHash(TlsCertificate);

    /// <summary>The certificate and its chain.</summary>
    public SslStreamCertificateContext TlsContext
    {
        get
        {
            _ = TlsCertificate; // reloads a changed --cert file, or renews the server's own
            lock (_lock) return _tlsContext;
        }
    }

    // ------------------------------------------------------------------ the certificate from Settings

    /// <summary>--cert is used, so Settings cannot change the certificate.</summary>
    public bool FromCommandLine => _options.CertPath is not null;

    /// <summary>Never loaded while --cert is used.</summary>
    public PemCertificate? Uploaded => _uploaded;

    /// <summary>
    /// Checks and saves a pasted certificate, serves it from the next connection on, and deletes the server's own
    /// certificate and authority. The file is renamed into place, so the certificate and key are always from one paste.
    /// </summary>
    /// <exception cref="CertificateProblemException">What is wrong with it, for the parent.</exception>
    public PemCertificate SetUploaded(string? certificatePem, string? privateKeyPem, DateTimeOffset now)
    {
        if (FromCommandLine) throw new InvalidOperationException("--cert is in use: Settings can't change the certificate.");
        var parsed = PemCertificate.Parse(certificatePem, privateKeyPem, now);
        lock (_lock)
        {
            WriteSecret(Path.Combine(_options.DataDir, UploadedFile), parsed.Pem);
            _uploaded = parsed;
            (_tls, _tlsContext) = (parsed.Certificate, parsed.Context);
            _nextUploadedExpiryWarning = default;
            UploadedLoadError = null;
            Ca = null;
            DeleteOwn(_options.DataDir, Log);
        }
        return parsed;
    }

    /// <summary>
    /// Goes back to a certificate of the server's own, with a new key and a new authority, because the old ones were
    /// deleted when the certificate was pasted.
    /// </summary>
    public bool RemoveUploaded()
    {
        lock (_lock)
        {
            File.Delete(Path.Combine(_options.DataDir, UploadedFile));
            UploadedLoadError = null;
            if (_uploaded is null) return false;
            var own = Own(LoadOrCreateSelfSigned(_options.DataDir));
            Ca = LocalCa.LoadOrCreate(_options.DataDir);
            (_tls, _tlsContext) = own;
            _uploaded = null;
            UpdateNames(_hostSetting);
            return true;
        }
    }

    /// <summary>A file that cannot be used must not stop the server: it says why and uses its own certificate.</summary>
    static PemCertificate? ReadUploaded(string dataDir, out string? error)
    {
        error = null;
        var path = Path.Combine(dataDir, UploadedFile);
        if (!File.Exists(path)) return null;
        try
        {
            var text = File.ReadAllText(path);
            // An expired one is still loaded (and warned about), because its proxy decides what to do with it.
            return PemCertificate.Parse(text, text, DateTimeOffset.MinValue);
        }
        catch (Exception ex) when (ex is CertificateProblemException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>Why <see cref="UploadedFile"/> could not be loaded at start.</summary>
    public string? UploadedLoadError { get; private set; }

    /// <summary>The server's own certificate files were found and deleted at start, because a pasted one replaced them.</summary>
    public bool DeletedOwnAtStart { get; private init; }

    static readonly string[] OwnFiles = ["tls-cert.pem", "tls-key.pem", LocalCa.CertFile, LocalCa.KeyFile];

    /// <summary>A file that cannot be deleted now is tried again at the next start. It is never used while a pasted certificate exists.</summary>
    static bool DeleteOwn(string dataDir, ILogger? log)
    {
        bool deleted = false;
        foreach (var name in OwnFiles)
        {
            var path = Path.Combine(dataDir, name);
            try
            {
                if (!File.Exists(path)) continue;
                File.Delete(path);
                deleted = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.LogWarning("Could not delete {Path}, the server's own certificate that the pasted one replaced ({Error}); trying again at the next start", path, ex.Message);
            }
        }
        return deleted;
    }

    void WarnIfUploadedRunsOut(PemCertificate uploaded)
    {
        var now = DateTime.UtcNow;
        if (now < _nextUploadedExpiryWarning || uploaded.Certificate.NotAfter.ToUniversalTime() >= now.AddDays(14)) return;
        lock (_lock)
        {
            if (now < _nextUploadedExpiryWarning) return;
            _nextUploadedExpiryWarning = now.AddDays(1);
        }
        Log?.LogWarning("The HTTPS certificate from Settings ({Subject}) runs out on {NotAfter:yyyy-MM-dd HH:mm} UTC: paste a new one under Settings › HTTPS certificate",
            uploaded.Certificate.Subject, uploaded.Certificate.NotAfter.ToUniversalTime());
    }

    static ECDsa LoadOrCreatePolicyKey(string path)
    {
        var key = ECDsa.Create();
        if (File.Exists(path))
        {
            key.ImportFromPem(File.ReadAllText(path));
            return key;
        }
        key.Dispose();
        key = PolicySigning.NewKey();
        WriteSecret(path, key.ExportECPrivateKeyPem());
        return key;
    }

    // Throws ArgumentException, so that the command line prints the reason instead of a stack trace.
    static (X509Certificate2, SslStreamCertificateContext) LoadPem(string certPath, string? keyPath)
    {
        if (keyPath is null) throw new ArgumentException("A certificate needs its private key: pass --key as well as --cert.");
        try
        {
            var cert = FromPem(certPath, keyPath);
            // The rest of a fullchain.pem goes out with the certificate. With the certificate alone, .NET looks for its
            // issuer once, here.
            var chain = new X509Certificate2Collection();
            chain.ImportFromPemFile(certPath);
            foreach (var c in chain.Where(c => c.RawData.AsSpan().SequenceEqual(cert.RawData)).ToList()) chain.Remove(c);
            return (cert, SslStreamCertificateContext.Create(cert, chain, offline: chain.Count > 0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            throw new ArgumentException($"Could not use the certificate {certPath} with the key {keyPath}: {ex.Message}");
        }
    }

    /// <summary>Renewed with the same key before it expires, so agents that pinned the key keep trusting the server.</summary>
    static X509Certificate2 LoadOrCreateSelfSigned(string dataDir)
    {
        var certPath = Path.Combine(dataDir, "tls-cert.pem");
        var keyPath = Path.Combine(dataDir, "tls-key.pem");
        if (File.Exists(certPath) && File.Exists(keyPath))
        {
            var existing = FromPem(certPath, keyPath);
            if (existing.NotAfter > DateTime.Now.AddDays(30)) return existing;
        }
        using var key = ECDsa.Create();
        if (File.Exists(keyPath)) key.ImportFromPem(File.ReadAllText(keyPath));
        else
        {
            key.GenerateKey(ECCurve.NamedCurves.nistP256);
            WriteSecret(keyPath, key.ExportECPrivateKeyPem());
        }
        var host = Dns.GetHostName();
        var req = new CertificateRequest($"CN=KidsCtrl server {host}", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));
        WriteSecret(certPath, cert.ExportCertificatePem());
        return FromPem(certPath, keyPath);
    }

    /// <summary>
    /// Windows' TLS (SChannel) cannot use a key that lives only in memory, which PEM loading gives, and fails every
    /// handshake. A trip through PKCS#12 gives it one it can use.
    /// </summary>
    public static X509Certificate2 FromPemFiles(string certPath, string keyPath) => FromPem(certPath, keyPath);

    static X509Certificate2 FromPem(string certPath, string keyPath) => ForTls(X509Certificate2.CreateFromPemFile(certPath, keyPath));

    /// <summary>See <see cref="FromPemFiles"/> for why Windows differs.</summary>
    public static X509Certificate2 ForTls(X509Certificate2 cert)
    {
        if (!OperatingSystem.IsWindows()) return cert;
        using (cert) return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>Only the server's own account can read it.</summary>
    public static void WriteSecret(string path, string content)
    {
        var tmp = path + ".tmp";
        if (OperatingSystem.IsWindows())
            File.WriteAllText(tmp, content);
        else
        {
            using var fs = new FileStream(tmp, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            using var w = new StreamWriter(fs);
            w.Write(content);
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Owner-only, so the database and keys are private to the server's account. On Windows: an own ACL for this account,
    /// SYSTEM and Administrators. A folder that already has an own ACL is left alone: install.bat makes it for the
    /// service's account, and a later set-password run by an administrator must not lock that account out.
    /// </summary>
    public static void SecureDirectory(string dir)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return;
            }
            if (new DirectoryInfo(dir).GetAccessControl().AreAccessRulesProtected) return;
            using var me = WindowsIdentity.GetCurrent();
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            SecurityIdentifier[] allowed = [me.User!, new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null)];
            foreach (var sid in allowed.Distinct())
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(dir).SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new ArgumentException($"Could not make the data folder {dir} private to this account: {ex.Message}");
        }
    }
}
