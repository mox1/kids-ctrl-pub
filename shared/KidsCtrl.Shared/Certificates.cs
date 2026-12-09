using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KidsCtrl.Shared;

/// <summary>
/// The name fields of one certificate from a verified signing chain. The server gets it in the inventory, so both sides
/// match rules the same way.
/// </summary>
public sealed class CertName
{
    Dictionary<string, List<string>> _fields = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>As Windows displays it, for example "CN=Microsoft Windows, O=Microsoft Corporation, ...".</summary>
    public string Dn { get; set; } = "";
    public string? Thumbprint { get; set; }

    /// <summary>By key: CN, O, OU, L, S, C, STREET, E, DC.</summary>
    public Dictionary<string, List<string>> Fields
    {
        get => _fields;
        set => _fields = new Dictionary<string, List<string>>(value ?? new(), StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<string> Values(string key) =>
        _fields.TryGetValue(key, out var v) ? v : Array.Empty<string>();

    public string? Get(string key) => Values(key).FirstOrDefault();

    public void Add(string key, string value)
    {
        if (!_fields.TryGetValue(key, out var list)) _fields[key] = list = new List<string>();
        list.Add(value);
    }

    /// <summary>Organization, else the common name. What a parent calls the publisher.</summary>
    [JsonIgnore]
    public string DisplayName => Get("O") ?? Get("CN") ?? Dn;

    /// <summary>"CN=x, O=y" from the fields present. CN and O are enough to identify a signer or issuer.</summary>
    public string? RuleValue()
    {
        var parts = new List<string>();
        if (Get("CN") is string cn) parts.Add($"CN={cn}");
        if (Get("O") is string o) parts.Add($"O={o}");
        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    static readonly Dictionary<string, string> OidToKey = new()
    {
        ["2.5.4.3"] = "CN", ["2.5.4.10"] = "O", ["2.5.4.11"] = "OU", ["2.5.4.7"] = "L", ["2.5.4.8"] = "S",
        ["2.5.4.6"] = "C", ["2.5.4.9"] = "STREET", ["1.2.840.113549.1.9.1"] = "E", ["0.9.2342.19200300.100.1.25"] = "DC",
    };

    public static CertName FromCertificate(X509Certificate2 cert)
    {
        var c = new CertName { Dn = cert.Subject, Thumbprint = cert.Thumbprint };
        foreach (var rdn in cert.SubjectName.EnumerateRelativeDistinguishedNames())
        {
            if (rdn.HasMultipleElements) continue;
            var oid = rdn.GetSingleElementType().Value;
            var value = rdn.GetSingleElementValue();
            if (oid is null || value is null || !OidToKey.TryGetValue(oid, out var key)) continue;
            c.Add(key, value);
        }
        return c;
    }

    /// <summary>For tests and fixtures. Commas inside values are not supported.</summary>
    public static CertName FromDn(string dn)
    {
        var c = new CertName { Dn = dn };
        foreach (var part in dn.Split(','))
        {
            int eq = part.IndexOf('=');
            if (eq > 0) c.Add(part[..eq].Trim().ToUpperInvariant(), part[(eq + 1)..].Trim());
        }
        return c;
    }
}

/// <summary>
/// Signer and issuer rule values, in two forms:
///   plain:  "Mozilla Corporation" matches the certificate's CN or O.
///   fields: "CN=Microsoft Windows Production PCA 2011, O=Microsoft Corporation": every field given must match.
/// Both are case-insensitive globs. Fields can be separated by commas or new lines, with spaces around '=', so text
/// copied from the Windows certificate dialog works. Commas inside a value ("O=Blizzard Entertainment, Inc.") are fine.
/// </summary>
public static class DnPattern
{
    const string Keys = "CN|O|OU|L|S|ST|C|E|EMAIL|STREET|DC";
    static readonly Regex StartsWithField = new($@"^\s*(?:{Keys})\s*=", RegexOptions.IgnoreCase);
    static readonly Regex FieldSeparator = new($@"(?:,|\r?\n)\s*(?=(?:{Keys})\s*=)", RegexOptions.IgnoreCase);

    public static List<(string Key, string Pattern)>? Parse(string value)
    {
        if (!StartsWithField.IsMatch(value)) return null;
        var fields = new List<(string, string)>();
        foreach (var part in FieldSeparator.Split(value.Trim()))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim().ToUpperInvariant() switch { "ST" => "S", "EMAIL" => "E", var k => k };
            var pattern = part[(eq + 1)..].Trim().TrimEnd(',').Trim().Trim('"');
            fields.Add((key, pattern));
        }
        return fields.Count > 0 ? fields : null;
    }

    public static bool Matches(CertName cert, string value)
    {
        var fields = Parse(value);
        if (fields is null)
        {
            var name = value.Trim();
            return cert.Values("CN").Concat(cert.Values("O")).Any(v => Glob.IsMatch(name, v));
        }
        return fields.All(f => cert.Values(f.Key).Any(v => Glob.IsMatch(f.Pattern, v)));
    }
}
