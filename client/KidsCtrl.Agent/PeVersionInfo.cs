using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace KidsCtrl.Agent;

/// <summary>
/// Reads the version resource in the PE file itself. The Windows version APIs substitute strings from a language .mui file
/// when one exists (OriginalFileName "charmap.exe.mui"). App Control and AppLocker use the file's own resource, so rules
/// must too.
/// </summary>
public sealed class PeVersionInfo
{
    public string? OriginalFileName { get; init; }
    public string? FileDescription { get; init; }
    public string? ProductName { get; init; }
    public string? CompanyName { get; init; }
    public string? FileVersionString { get; init; }
    /// <summary>From VS_FIXEDFILEINFO, for version-range rules.</summary>
    public Version? FileVersion { get; init; }

    const int MaxVersionResource = 256 * 1024;

    public static PeVersionInfo? Read(string path)
    {
        try
        {
            using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Read(h);
        }
        catch { return null; }
    }

    internal static byte[] ReadAt(SafeFileHandle h, long offset, int count)
    {
        var buf = new byte[count];
        int got = 0;
        while (got < count)
        {
            int n = RandomAccess.Read(h, buf.AsSpan(got), offset + got);
            if (n <= 0) break;
            got += n;
        }
        return got == count ? buf : buf[..got];
    }

    static PeVersionInfo? Read(SafeFileHandle h)
    {
        long fileLen = RandomAccess.GetLength(h);
        var dos = ReadAt(h, 0, 64);
        if (dos.Length < 64 || dos[0] != 'M' || dos[1] != 'Z') return null;
        int peOff = BinaryPrimitives.ReadInt32LittleEndian(dos.AsSpan(0x3C));
        if (peOff <= 0 || peOff > fileLen - 24) return null;

        var coff = ReadAt(h, peOff, 24);
        if (coff.Length < 24 || coff[0] != 'P' || coff[1] != 'E' || coff[2] != 0 || coff[3] != 0) return null;
        int numSections = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(6));
        int optSize = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(20));
        var opt = ReadAt(h, peOff + 24, optSize);
        if (opt.Length < optSize || optSize < 96) return null;

        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(opt);
        int ddBase = magic switch { 0x10B => 96, 0x20B => 112, _ => -1 };
        if (ddBase < 0) return null;
        int numDirs = (int)BinaryPrimitives.ReadUInt32LittleEndian(opt.AsSpan(ddBase - 4));
        if (numDirs < 3 || ddBase + 3 * 8 > optSize) return null;
        uint rsrcRva = BinaryPrimitives.ReadUInt32LittleEndian(opt.AsSpan(ddBase + 2 * 8));
        if (rsrcRva == 0) return null;

        // Section table, for RVA -> file offset.
        var secs = ReadAt(h, peOff + 24 + optSize, numSections * 40);
        if (secs.Length < numSections * 40) return null;
        long RvaToOffset(uint rva)
        {
            for (int i = 0; i < numSections; i++)
            {
                var s = secs.AsSpan(i * 40, 40);
                uint vsize = BinaryPrimitives.ReadUInt32LittleEndian(s[8..]);
                uint va = BinaryPrimitives.ReadUInt32LittleEndian(s[12..]);
                uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(s[16..]);
                uint rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(s[20..]);
                uint span = Math.Max(vsize, rawSize);
                if (rva >= va && rva < va + span) return (long)rva - va + rawPtr;
            }
            return -1;
        }

        long rsrcBase = RvaToOffset(rsrcRva);
        if (rsrcBase < 0) return null;

        // Resource tree: type (RT_VERSION = 16) -> name (first) -> language (first) -> data entry.
        uint? FindEntry(uint dirOffset, uint? wantId)
        {
            var hdr = ReadAt(h, rsrcBase + dirOffset, 16);
            if (hdr.Length < 16) return null;
            int named = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(12));
            int ids = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(14));
            int total = named + ids;
            if (total == 0 || total > 4096) return null;
            var entries = ReadAt(h, rsrcBase + dirOffset + 16, total * 8);
            for (int i = 0; i < total && (i + 1) * 8 <= entries.Length; i++)
            {
                uint name = BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(i * 8));
                uint off = BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(i * 8 + 4));
                bool isNamed = (name & 0x80000000) != 0;
                if (wantId is null || (!isNamed && name == wantId)) return off;
            }
            return null;
        }

        var typeEntry = FindEntry(0, 16);
        if (typeEntry is not uint t || (t & 0x80000000) == 0) return null;
        var nameEntry = FindEntry(t & 0x7FFFFFFF, null);
        if (nameEntry is not uint n || (n & 0x80000000) == 0) return null;
        var langEntry = FindEntry(n & 0x7FFFFFFF, null);
        if (langEntry is not uint l || (l & 0x80000000) != 0) return null;

        var dataEntry = ReadAt(h, rsrcBase + l, 16);
        if (dataEntry.Length < 16) return null;
        uint dataRva = BinaryPrimitives.ReadUInt32LittleEndian(dataEntry);
        uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(dataEntry.AsSpan(4));
        if (dataSize == 0 || dataSize > MaxVersionResource) return null;
        long dataOff = RvaToOffset(dataRva);
        if (dataOff < 0) return null;
        var vi = ReadAt(h, dataOff, (int)dataSize);
        return ParseVersionInfo(vi);
    }

    // ---- VS_VERSIONINFO: nested blocks of { wLength, wValueLength, wType, szKey, pad, Value, pad, Children }

    readonly record struct Block(int Start, int End, string Key, int ValueStart, int ValueBytes, int ChildrenStart);

    static Block? ParseBlock(byte[] b, int pos, int limit)
    {
        if (pos + 6 > limit) return null;
        int len = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos));
        int valLen = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos + 2));
        int type = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos + 4));
        if (len < 6 || pos + len > limit) return null;
        int end = pos + len;
        int k = pos + 6;
        var key = new StringBuilder();
        while (k + 1 < end)
        {
            char c = (char)BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(k));
            k += 2;
            if (c == '\0') break;
            key.Append(c);
        }
        int valueStart = Align4(k);
        bool isText = type == 1;
        int valueBytes = isText ? valLen * 2 : valLen;
        if (valueStart + valueBytes > end) valueBytes = Math.Max(0, end - valueStart);
        int children = Align4(valueStart + valueBytes);
        return new Block(pos, end, key.ToString(), valueStart, valueBytes, children);
    }

    static int Align4(int x) => (x + 3) & ~3;

    static IEnumerable<Block> Children(byte[] b, Block parent)
    {
        int p = parent.ChildrenStart;
        while (p < parent.End)
        {
            var c = ParseBlock(b, p, parent.End);
            if (c is null) yield break;
            yield return c.Value;
            p = Align4(c.Value.End);
        }
    }

    static PeVersionInfo? ParseVersionInfo(byte[] b)
    {
        var root = ParseBlock(b, 0, b.Length);
        if (root is not Block r || r.Key != "VS_VERSION_INFO") return null;

        Version? ver = null;
        if (r.ValueBytes >= 52 && BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(r.ValueStart)) == 0xFEEF04BD)
        {
            uint ms = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(r.ValueStart + 8));
            uint ls = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(r.ValueStart + 12));
            ver = new Version((int)(ms >> 16), (int)(ms & 0xFFFF), (int)(ls >> 16), (int)(ls & 0xFFFF));
        }

        // Prefer US English Unicode, then any string table.
        Dictionary<string, string>? chosen = null;
        foreach (var sfi in Children(b, r).Where(c => c.Key == "StringFileInfo"))
        {
            foreach (var table in Children(b, sfi))
            {
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in Children(b, table))
                {
                    // Text whatever wType says: WiX (vcredist, every Burn bundle) writes 0, with the length in bytes.
                    if (s.ValueBytes <= 0) continue;
                    var v = Encoding.Unicode.GetString(b, s.ValueStart, s.ValueBytes).TrimEnd('\0').Trim();
                    if (v.Length > 0) dict[s.Key] = v;
                }
                if (chosen is null || table.Key.StartsWith("0409", StringComparison.OrdinalIgnoreCase)) chosen = dict;
            }
        }

        string? Get(string k) => chosen != null && chosen.TryGetValue(k, out var v) ? v : null;
        return new PeVersionInfo
        {
            OriginalFileName = Get("OriginalFilename"),
            FileDescription = Get("FileDescription"),
            ProductName = Get("ProductName"),
            CompanyName = Get("CompanyName"),
            FileVersionString = Get("FileVersion"),
            FileVersion = ver,
        };
    }
}
