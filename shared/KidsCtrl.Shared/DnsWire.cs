using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace KidsCtrl.Shared;

/// <summary>
/// Just enough of DNS (RFC 1035) for one DNS-over-HTTPS question (RFC 8484), which the PC asks its Cloudflare Gateway
/// address about a site.
/// </summary>
public static class DnsWire
{
    public const ushort TypeA = 1;
    public const ushort TypeAaaa = 28;
    public const string MediaType = "application/dns-message";

    /// <summary>Rcode: 0 = no error, 3 = no such name.</summary>
    public sealed record Answer(int Rcode, List<IPAddress> Addresses)
    {
        /// <summary>Gateway's answer for a blocked name while its block page is off: 0.0.0.0 (A) or :: (AAAA).</summary>
        public bool Blocked => Addresses.Any(a => a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any));
    }

    /// <summary>A recursive query. ID 0, as RFC 8484 recommends, so that answers are cacheable.</summary>
    public static byte[] Query(string name, ushort type = TypeA)
    {
        var labels = name.TrimEnd('.').Split('.');
        if (labels.Any(l => l.Length is 0 or > 63) || name.Length > 253) throw new ArgumentException($"Not a host name: {name}", nameof(name));
        var buffer = new List<byte>(18 + name.Length)
        {
            0, 0,       // ID
            0x01, 0,    // flags: recursion desired
            0, 1,       // one question
            0, 0, 0, 0, 0, 0,
        };
        foreach (var label in labels)
        {
            var bytes = Encoding.ASCII.GetBytes(label.ToLowerInvariant());
            buffer.Add((byte)bytes.Length);
            buffer.AddRange(bytes);
        }
        buffer.Add(0);
        buffer.Add((byte)(type >> 8)); buffer.Add((byte)type);
        buffer.Add(0); buffer.Add(1);  // class IN
        return buffer.ToArray();
    }

    /// <summary>The A and AAAA records of the answer section. The server follows CNAMEs.</summary>
    public static Answer Parse(ReadOnlySpan<byte> m)
    {
        if (m.Length < 12) throw new FormatException("The DNS answer is too short.");
        if ((m[2] & 0x80) == 0) throw new FormatException("Not a DNS answer.");
        int rcode = m[3] & 0x0F;
        int questions = BinaryPrimitives.ReadUInt16BigEndian(m[4..]);
        int answers = BinaryPrimitives.ReadUInt16BigEndian(m[6..]);
        int pos = 12;
        for (int i = 0; i < questions; i++) pos = SkipName(m, pos) + 4;
        var addresses = new List<IPAddress>();
        for (int i = 0; i < answers; i++)
        {
            pos = SkipName(m, pos);
            if (pos + 10 > m.Length) throw new FormatException("The DNS answer is cut short.");
            var type = BinaryPrimitives.ReadUInt16BigEndian(m[pos..]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(m[(pos + 8)..]);
            pos += 10;
            if (pos + length > m.Length) throw new FormatException("The DNS answer is cut short.");
            if (type == TypeA && length == 4 || type == TypeAaaa && length == 16) addresses.Add(new IPAddress(m.Slice(pos, length)));
            pos += length;
        }
        return new Answer(rcode, addresses);
    }

    /// <summary>A name is labels that end in a zero byte, or in a 2-byte pointer to an earlier name.</summary>
    static int SkipName(ReadOnlySpan<byte> m, int pos)
    {
        while (true)
        {
            if (pos >= m.Length) throw new FormatException("The DNS answer is cut short.");
            var len = m[pos];
            if (len == 0) return pos + 1;
            if ((len & 0xC0) == 0xC0) return pos + 2;
            if ((len & 0xC0) != 0) throw new FormatException("The DNS answer has an unknown label type.");
            pos += 1 + len;
        }
    }

    /// <summary>
    /// Only real internet names are sent to Cloudflare: never addresses, names without a dot, or names reserved for local networks.
    /// </summary>
    public static string? CheckableHost(string? host)
    {
        var h = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (h.Length is 0 or > 253 || !h.Contains('.') || IPAddress.TryParse(h.Trim('[', ']'), out _)) return null;
        if (h.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))) return null;
        foreach (var local in LocalSuffixes)
            if (h == local || h.EndsWith("." + local, StringComparison.Ordinal)) return null;
        return h;
    }

    static readonly string[] LocalSuffixes = ["localhost", "local", "lan", "home", "home.arpa", "internal", "intranet", "corp", "localdomain", "test", "invalid"];
}
