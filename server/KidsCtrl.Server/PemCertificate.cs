using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>The message is for the parent page.</summary>
public sealed class CertificateProblemException(string message) : Exception(message);

/// <summary>
/// An HTTPS certificate from PEM text: the certificate with its private key, and its chain. A parent pastes it into
/// Settings (for example a Cloudflare Origin CA certificate, or Let's Encrypt's fullchain.pem and privkey.pem). Reading
/// it checks what would otherwise show later as failed connections: the key matches, the certificate is for servers,
/// names a website, and has not expired.
/// </summary>
public sealed class PemCertificate
{
    /// <summary>More than any real chain or key needs. A bigger paste is something else.</summary>
    public const int MaxCertificatePem = 64 * 1024, MaxKeyPem = 16 * 1024;
    const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    public X509Certificate2 Certificate { get; }
    /// <summary>In the order given. Sent to browsers after the server's own.</summary>
    public X509Certificate2Collection Chain { get; }
    /// <summary>The certificate and its chain, put together once.</summary>
    public SslStreamCertificateContext Context { get; }
    /// <summary>Its DNS names. "*.example.com" covers one label.</summary>
    public IReadOnlyList<string> Names { get; }
    /// <summary>As pairing uses it (<see cref="Pairing.KeyHash"/>).</summary>
    public byte[] KeyHash { get; }
    /// <summary>Certificate, chain and PKCS#8 key as one PEM text, as kept on disk.</summary>
    public string Pem { get; }

    PemCertificate(X509Certificate2 certificate, X509Certificate2Collection chain, string pem)
    {
        Certificate = ServerKeys.ForTls(certificate);
        Chain = chain;
        Pem = pem;
        Names = DnsNames(certificate);
        KeyHash = Pairing.KeyHash(certificate);
        // With the chain, nothing is fetched. A certificate alone lets .NET look for its issuer once, here.
        Context = SslStreamCertificateContext.Create(Certificate, chain, offline: chain.Count > 0);
    }

    /// <summary>
    /// One or more PEM certificates, and the private key (PKCS#8, RSA or EC, no passphrase). The key can also be in the
    /// certificate text.
    /// </summary>
    /// <exception cref="CertificateProblemException">What is wrong, for the parent.</exception>
    public static PemCertificate Parse(string? certificatePem, string? privateKeyPem, DateTimeOffset now)
    {
        // Every block starts on its own line, also when a paste lost the line break between two blocks.
        static string Clean(string? text) => (text ?? "").Trim().Replace("-----BEGIN ", "\n-----BEGIN ").TrimStart();
        var certText = Clean(certificatePem);
        var keyText = Clean(privateKeyPem);
        if (certText.Length == 0) throw new CertificateProblemException("Paste the certificate (it starts with -----BEGIN CERTIFICATE-----).");
        if (certText.Length > MaxCertificatePem || keyText.Length > MaxKeyPem)
            throw new CertificateProblemException("That is too long to be a certificate and its key.");
        if (keyText.Length == 0) keyText = certText;   // one file with both
        if (keyText.Contains("ENCRYPTED", StringComparison.Ordinal))
            throw new CertificateProblemException("The private key is protected with a passphrase, which KidsCtrl can't ask for. Save it without one first (openssl pkey -in key.pem -out key-plain.pem) and paste that.");
        if (!keyText.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
            throw new CertificateProblemException("Paste the private key too (it starts with -----BEGIN PRIVATE KEY-----, -----BEGIN RSA PRIVATE KEY----- or -----BEGIN EC PRIVATE KEY-----).");

        var all = new X509Certificate2Collection();
        try { all.ImportFromPem(certText); }
        catch (CryptographicException) { throw new CertificateProblemException("The certificate couldn't be read. Paste the whole PEM text, from -----BEGIN CERTIFICATE----- to -----END CERTIFICATE-----."); }
        if (all.Count == 0)
            throw new CertificateProblemException(certText.Contains("PRIVATE KEY-----", StringComparison.Ordinal)
                ? "The certificate box holds a private key but no certificate. The certificate starts with -----BEGIN CERTIFICATE-----."
                : "No certificate found. Paste the whole PEM text, from -----BEGIN CERTIFICATE----- to -----END CERTIFICATE-----.");

        // The server's certificate is the one the key belongs to, in any order.
        X509Certificate2? own = null;
        foreach (var candidate in all)
        {
            try { own = X509Certificate2.CreateFromPem(candidate.ExportCertificatePem(), keyText); break; }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException) { }
        }
        if (own is null)
            throw new CertificateProblemException("The private key doesn't belong to this certificate, or isn't a key KidsCtrl can read (an RSA or ECDSA key in PEM, without a passphrase).");

        var subject = own.GetNameInfo(X509NameType.SimpleName, false) is { Length: > 0 } cn ? cn : own.Subject;
        if (own.NotAfter.ToUniversalTime() <= now.UtcDateTime)
            throw new CertificateProblemException($"That certificate ({subject}) expired on {own.NotAfter.ToUniversalTime():yyyy-MM-dd}. Get a new one and paste that.");
        if (own.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault() is { } uses
            && !uses.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == ServerAuthentication))
            throw new CertificateProblemException($"That certificate ({subject}) isn't one for servers: its allowed uses don't include server authentication.");
        if (DnsNames(own).Count == 0)
            throw new CertificateProblemException($"That certificate ({subject}) has no DNS name, so browsers won't accept it.");
        using (var rsa = own.GetRSAPublicKey())
            if (rsa is { KeySize: < 2048 })
                throw new CertificateProblemException($"That certificate's RSA key has {rsa.KeySize} bits. Browsers and proxies want at least 2048.");

        var chain = new X509Certificate2Collection();
        foreach (var c in all)
            if (!c.RawData.AsSpan().SequenceEqual(own.RawData)) chain.Add(c);

        string keyPem;
        using (var rsa = own.GetRSAPrivateKey())
        using (var ec = own.GetECDsaPrivateKey())
            keyPem = (rsa as AsymmetricAlgorithm ?? ec)?.ExportPkcs8PrivateKeyPem()
                     ?? throw new CertificateProblemException("That kind of key isn't supported: use an RSA or ECDSA certificate.");
        var pem = string.Join("\n", new[] { own.ExportCertificatePem() }.Concat(chain.Select(c => c.ExportCertificatePem())).Append(keyPem)) + "\n";
        try { return new PemCertificate(own, chain, pem); }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or NotSupportedException)
        {
            throw new CertificateProblemException("That certificate can't be used for HTTPS on this server: " + ex.Message);
        }
    }

    /// <summary>
    /// <paramref name="serverName"/> is TLS's server name. A connection without one (to an IP address) is never covered.
    /// </summary>
    public bool Covers(string? serverName) => !string.IsNullOrEmpty(serverName) && Names.Any(n => Matches(n, serverName.TrimEnd('.')));

    /// <summary>"*.example.com" covers "kids.example.com", not "example.com" or "a.kids.example.com" (RFC 6125).</summary>
    public static bool Matches(string pattern, string host)
    {
        if (!pattern.StartsWith("*.", StringComparison.Ordinal)) return pattern.Equals(host, StringComparison.OrdinalIgnoreCase);
        int dot = host.IndexOf('.');
        return dot > 0 && host[dot..].Equals(pattern[1..], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Its subject alternative names, or for an old certificate without any, its common name.</summary>
    static List<string> DnsNames(X509Certificate2 cert)
    {
        var names = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(e => e.EnumerateDnsNames())
            .Select(n => n.Trim().TrimEnd('.').ToLowerInvariant()).Where(n => n.Length > 0).Distinct().ToList();
        if (names.Count == 0 && cert.GetNameInfo(X509NameType.DnsName, false) is { Length: > 0 } cn && cn.Contains('.') && !cn.Contains(' '))
            names.Add(cn.ToLowerInvariant());
        return names;
    }
}
