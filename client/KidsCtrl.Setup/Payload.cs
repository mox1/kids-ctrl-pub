using System.Buffers.Binary;

namespace KidsCtrl.Setup;

/// <summary>
/// The client that the setup installs: payload.zip, which build.sh appends to KidsCtrl-Setup.exe after compiling it,
/// followed by the zip's length (8 bytes, little-endian) and <see cref="Magic"/>. The Authenticode signature comes after
/// that, so it covers the payload too. Appending, not embedding, lets a GitHub runner compile the setup while the signed
/// programs in the payload are made and signed in WSL.
/// </summary>
public static class Payload
{
    public static ReadOnlySpan<byte> Magic => "KCPAYLD1"u8;

    /// <summary>The zip, read into memory. Null when the file has none.</summary>
    public static MemoryStream? Open(string exe)
    {
        using var file = File.OpenRead(exe);
        long end = SignatureStart(file) ?? file.Length;
        // A signing tool may put up to 7 zeros before the signature, which starts on an 8-byte boundary.
        var tail = new byte[(int)Math.Min(end, 32)];
        file.Position = end - tail.Length;
        file.ReadExactly(tail);
        int at = tail.AsSpan().LastIndexOf(Magic);
        if (at < 8) return null;
        long length = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(at - 8));
        long zipEnd = end - tail.Length + at - 8;
        if (length <= 0 || length > zipEnd || length > int.MaxValue) return null;
        var zip = new byte[length];
        file.Position = zipEnd - length;
        file.ReadExactly(zip);
        return new MemoryStream(zip, writable: false);
    }

    /// <summary>Where the Authenticode signature starts (PE data directory 4). Null when the file is not signed.</summary>
    static long? SignatureStart(FileStream file)
    {
        var header = new byte[1024];
        file.Position = 0;
        int n = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        if (n < 0x40 || header[0] != 'M' || header[1] != 'Z') return null;
        int pe = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x3C));
        int optional = pe + 24;
        if (pe < 0 || optional + 2 > n || !header.AsSpan(pe, 4).SequenceEqual("PE\0\0"u8)) return null;
        bool pe32Plus = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(optional)) == 0x20B;
        int entry = optional + (pe32Plus ? 112 : 96) + 4 * 8;
        if (entry + 8 > n) return null;
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(entry));
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(entry + 4));
        return size > 0 && offset > 0 && offset <= file.Length ? offset : null;
    }
}
