using System.Formats.Asn1;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace KidsCtrl.Server;

/// <summary>
/// The server's own certificate authority, which issues its HTTPS certificate when there is no --cert. A parent who trusts
/// it on a device gets a browser that trusts the parent page, which background Web Push needs. Name constraints limit it
/// to this server's names and private addresses, so even its key cannot vouch for a public website. The HTTPS key stays
/// the same when the certificate is issued again, so PCs that pin it keep trusting the server.
/// </summary>
public sealed class LocalCa
{
    public const string CertFile = "ca-cert.pem", KeyFile = "ca-key.pem";
    /// <summary>Apple's browsers refuse server certificates valid longer than 825 days, also from a trusted CA.</summary>
    static readonly TimeSpan LeafLifetime = TimeSpan.FromDays(397);

    public X509Certificate2 Certificate { get; }
    readonly ECDsa _key;
    readonly HashSet<string> _dns;

    /// <summary>Loopback and the private ranges.</summary>
    static readonly (IPAddress Network, int Bits)[] PrivateRanges =
    [
        (IPAddress.Parse("127.0.0.0"), 8), (IPAddress.Parse("10.0.0.0"), 8), (IPAddress.Parse("172.16.0.0"), 12),
        (IPAddress.Parse("192.168.0.0"), 16), (IPAddress.Parse("169.254.0.0"), 16),
        (IPAddress.IPv6Loopback, 128), (IPAddress.Parse("fc00::"), 7), (IPAddress.Parse("fe80::"), 10),
    ];

    LocalCa(X509Certificate2 cert, ECDsa key)
    {
        Certificate = cert;
        _key = key;
        _dns = Constraints(cert);
    }

    public static bool IsPrivate(IPAddress ip) => PrivateRanges.Any(r => InRange(ip, r.Network, r.Bits));

    static bool InRange(IPAddress ip, IPAddress network, int bits)
    {
        if (ip.AddressFamily != network.AddressFamily) return false;
        var a = ip.GetAddressBytes();
        var n = network.GetAddressBytes();
        for (int i = 0; i < a.Length && bits > 0; i++, bits -= 8)
        {
            int mask = bits >= 8 ? 0xFF : 0xFF << (8 - bits) & 0xFF;
            if ((a[i] & mask) != (n[i] & mask)) return false;
        }
        return true;
    }

    /// <summary>"AB:CD:..." (SHA-256 of the certificate), to compare with what a device shows.</summary>
    public string Fingerprint => string.Join(":", Convert.ToHexString(SHA256.HashData(Certificate.RawData)).Chunk(2).Select(c => new string(c)));

    /// <summary>For downloading onto a device.</summary>
    public byte[] Der => Certificate.RawData;

    public static LocalCa LoadOrCreate(string dataDir)
    {
        var certPath = Path.Combine(dataDir, CertFile);
        var keyPath = Path.Combine(dataDir, KeyFile);
        if (File.Exists(certPath) && File.Exists(keyPath))
        {
            var key = ECDsa.Create();
            key.ImportFromPem(File.ReadAllText(keyPath));
            var cert = X509Certificate2.CreateFromPem(File.ReadAllText(certPath));
            if (cert.NotAfter > DateTime.Now.AddDays(LeafLifetime.TotalDays + 30)) return new LocalCa(cert, key);
        }
        var (dns, ips) = Names(null);
        return Create(dataDir, dns, ips);
    }

    /// <summary>Valid 10 years. Addresses are limited to the private ranges.</summary>
    public static LocalCa Create(string dataDir, IReadOnlyCollection<string> dns, IReadOnlyCollection<IPAddress> ips)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=KidsCtrl on {Dns.GetHostName()}, O=KidsCtrl family server", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(NameConstraints(dns, ips));
        var now = DateTimeOffset.UtcNow;
        using var made = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        ServerKeys.WriteSecret(Path.Combine(dataDir, KeyFile), key.ExportECPrivateKeyPem());
        ServerKeys.WriteSecret(Path.Combine(dataDir, CertFile), made.ExportCertificatePem());
        return new LocalCa(X509Certificate2.CreateFromPem(made.ExportCertificatePem()), key);
    }

    /// <summary>This machine's name, the server name from Settings, localhost, and this machine's addresses.</summary>
    public static (List<string> Dns, List<IPAddress> Ips) Names(string? hostSetting)
    {
        var dns = new List<string> { "localhost" };
        void AddDns(string? n) { if (!string.IsNullOrWhiteSpace(n) && !dns.Contains(n.ToLowerInvariant())) dns.Add(n.ToLowerInvariant()); }
        AddDns(Dns.GetHostName());
        var ips = new List<IPAddress> { IPAddress.Loopback, IPAddress.IPv6Loopback };
        if (hostSetting is { Length: > 0 })
        {
            var host = PolicyService.HostOf(hostSetting);
            if (IPAddress.TryParse(host, out var ip)) { if (IsPrivate(ip) && !ips.Contains(ip)) ips.Add(ip); }
            else AddDns(host);
        }
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address) && IsPrivate(a.Address) && !ips.Contains(a.Address))
                        ips.Add(a.Address);
        }
        catch (Exception) { /* e.g. no netlink under a sandbox: the names alone will do */ }
        return (dns, ips);
    }

    /// <summary>Private addresses are always within the constraints.</summary>
    public bool Covers(IEnumerable<string> dns, IEnumerable<IPAddress> ips) =>
        dns.All(d => _dns.Any(c => d.Equals(c, StringComparison.OrdinalIgnoreCase) || d.EndsWith("." + c, StringComparison.OrdinalIgnoreCase))) &&
        ips.All(IsPrivate);

    /// <summary>Not issued by <paramref name="ca"/>, a name is missing, or it expires within 30 days.</summary>
    public static bool NeedsReissue(X509Certificate2 cert, LocalCa ca, IEnumerable<string> dns, IEnumerable<IPAddress> ips)
    {
        if (cert.Issuer != ca.Certificate.Subject || cert.NotAfter < DateTime.Now.AddDays(30)) return true;
        var san = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        if (san is null) return true;
        var names = san.EnumerateDnsNames().Select(n => n.ToLowerInvariant()).ToHashSet();
        var addresses = san.EnumerateIPAddresses().ToHashSet();
        return !dns.All(names.Contains) || !ips.All(addresses.Contains);
    }

    /// <summary>With the unchanged HTTPS key (tls-key.pem). Saved as tls-cert.pem.</summary>
    public X509Certificate2 Issue(string dataDir, IReadOnlyCollection<string> dns, IReadOnlyCollection<IPAddress> ips)
    {
        var keyPath = Path.Combine(dataDir, "tls-key.pem");
        var certPath = Path.Combine(dataDir, "tls-cert.pem");
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(keyPath));
        var req = new CertificateRequest($"CN={dns.Skip(1).FirstOrDefault() ?? "localhost"}, O=KidsCtrl family server", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var d in dns) san.AddDnsName(d);
        foreach (var ip in ips) san.AddIpAddress(ip);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Certificate, true, false));
        var now = DateTimeOffset.UtcNow;
        var notAfter = now + LeafLifetime < Certificate.NotAfter ? now + LeafLifetime : new DateTimeOffset(Certificate.NotAfter.ToUniversalTime());
        using var leaf = req.Create(Certificate.SubjectName, X509SignatureGenerator.CreateForECDsa(_key), now.AddDays(-1), notAfter,
            RandomNumberGenerator.GetBytes(16));
        ServerKeys.WriteSecret(certPath, leaf.ExportCertificatePem());
        return ServerKeys.FromPemFiles(certPath, keyPath);
    }

    /// <summary>RFC 5280 4.2.1.10: only these DNS names (and their subdomains) and these addresses.</summary>
    static X509Extension NameConstraints(IEnumerable<string> dns, IEnumerable<IPAddress> ips)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
        {
            foreach (var d in dns)
                using (w.PushSequence()) w.WriteCharacterString(UniversalTagNumber.IA5String, d, new Asn1Tag(TagClass.ContextSpecific, 2));
            foreach (var (network, bits) in PrivateRanges)
            {
                var addr = network.GetAddressBytes();
                var mask = new byte[addr.Length];
                for (int i = 0, left = bits; i < mask.Length; i++, left -= 8) mask[i] = (byte)(left >= 8 ? 0xFF : left > 0 ? 0xFF << (8 - left) : 0);
                using (w.PushSequence()) w.WriteOctetString([.. addr, .. mask], new Asn1Tag(TagClass.ContextSpecific, 7));
            }
        }
        return new X509Extension("2.5.29.30", w.Encode(), critical: true);
    }

    static HashSet<string> Constraints(X509Certificate2 ca)
    {
        var dns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ext = ca.Extensions.Cast<X509Extension>().FirstOrDefault(e => e.Oid?.Value == "2.5.29.30");
        if (ext is null) return dns;
        try
        {
            var r = new AsnReader(ext.RawData, AsnEncodingRules.DER).ReadSequence();
            var permitted = r.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
            while (permitted.HasData)
            {
                var subtree = permitted.ReadSequence();
                var tag = subtree.PeekTag();
                if (tag.HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 2)))
                    dns.Add(subtree.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 2)));
                else subtree.ReadEncodedValue();
            }
        }
        catch (AsnContentException) { }
        return dns;
    }
}
