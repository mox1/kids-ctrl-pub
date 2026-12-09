using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Core;

/// <summary>
/// A program file's SHA-1, read gently: past the file cache (FILE_FLAG_NO_BUFFERING, so no RAM fills and the disk sees
/// the thread's own priority), in 1 MiB pieces, never faster than <see cref="BytesPerSecond"/>.
/// </summary>
public static class FileHash
{
    public const int BytesPerSecond = 4 << 20;
    const int Chunk = 1 << 20, Sector = 4096;
    const FileOptions NoBuffering = (FileOptions)0x20000000;

    /// <summary>Unbuffered reads need a sector-aligned buffer, and a pinned array never moves.</summary>
    public static Memory<byte> NewBuffer()
    {
        var raw = GC.AllocateUninitializedArray<byte>(Chunk + Sector, pinned: true);
        return raw.AsMemory((int)((Sector - Marshal.UnsafeAddrOfPinnedArrayElement(raw, 0) % Sector) % Sector), Chunk);
    }

    /// <summary>
    /// Lower-case hex. Null when unreadable, when the file changed size or time around the read, or when cancelled.
    /// </summary>
    public static string? Sha1(InventoryItem item, Memory<byte> buffer, CancellationToken ct)
    {
        try
        {
            if (!Same(item)) return null;
            using var h = File.OpenHandle(item.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, NoBuffering);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var clock = Stopwatch.StartNew();
            long done = 0;
            int n;
            do
            {
                n = RandomAccess.Read(h, buffer.Span, done);
                sha.AppendData(buffer.Span[..n]);
                done += n;
                var ahead = TimeSpan.FromSeconds((double)done / BytesPerSecond) - clock.Elapsed;
                if (ahead > TimeSpan.Zero && ct.WaitHandle.WaitOne(ahead)) return null;
            } while (n == buffer.Length);
            // A short read would give a wrong hash, so return none.
            return done == RandomAccess.GetLength(h) && Same(item) ? Convert.ToHexStringLower(sha.GetHashAndReset()) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    static bool Same(InventoryItem item)
    {
        var fi = new FileInfo(item.Path);
        return fi.Exists && fi.Length == item.Size && new DateTimeOffset(fi.LastWriteTimeUtc) == item.Modified;
    }
}
