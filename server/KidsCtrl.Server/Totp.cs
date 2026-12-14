using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace KidsCtrl.Server;

/// <summary>
/// Two-step sign-in: time-based one-time codes (RFC 6238) with the settings that every authenticator app takes: HMAC-SHA1,
/// 6 digits, 30 seconds. Each parent's secret is 20 random bytes in server.db (users.mfa_secret).
/// </summary>
public static class Totp
{
    public const int SecretBytes = 20, Digits = 6, StepSeconds = 30;

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretBytes);

    public static long Step(DateTimeOffset now) => now.ToUnixTimeSeconds() / StepSeconds;

    public static string Code(byte[] secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(secret, counter, hash);
        var value = BinaryPrimitives.ReadInt32BigEndian(hash[(hash[^1] & 0x0f)..]) & 0x7fffffff;
        return (value % 1_000_000).ToString("D6");
    }

    /// <summary>
    /// The time step of <paramref name="typed"/> if it is the code of now, or of one step before or after (a phone clock
    /// that is a little off), and newer than <paramref name="lastStep"/>, the parent's last used code. Null otherwise.
    /// </summary>
    public static long? Match(byte[] secret, string? typed, DateTimeOffset now, long lastStep)
    {
        var code = new string((typed ?? "").Where(c => c != ' ').ToArray());   // apps show "123 456"
        if (code.Length != Digits || !code.All(char.IsAsciiDigit)) return null;
        long? found = null;
        var current = Step(now);
        for (var step = current - 1; step <= current + 1; step++)
            if (step > lastStep && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, step)), Encoding.ASCII.GetBytes(code)))
                found = step;
        return found;
    }

    /// <summary>RFC 4648 base32 without padding: the key that apps take when typed in, and in the QR code's URI.</summary>
    public static string Base32(byte[] data)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            for (bits += 8; bits >= 5; bits -= 5) sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    /// <summary>What the QR code holds. Algorithm, digits and period are left out: every app's defaults are these.</summary>
    public static string KeyUri(string email, byte[] secret) =>
        $"otpauth://totp/KidsCtrl:{Uri.EscapeDataString(email)}?secret={Base32(secret)}&issuer=KidsCtrl";
}

/// <summary>Wrong codes per parent: after <see cref="Max"/> in <see cref="Window"/>, that parent's codes are refused until it ends.</summary>
public sealed class WrongCodes(TimeProvider time)
{
    public const int Max = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    // shortcut: kept in memory, so a restart clears it; move it to server.db if a visitor could ever restart the server.
    readonly ConcurrentDictionary<long, (int Count, DateTimeOffset Since)> _wrong = new();

    public bool Locked(long parentId) =>
        _wrong.TryGetValue(parentId, out var w) && w.Count >= Max && time.GetUtcNow() - w.Since < Window;

    public void Add(long parentId)
    {
        var now = time.GetUtcNow();
        _wrong.AddOrUpdate(parentId, (1, now), (_, w) => now - w.Since >= Window ? (1, now) : (w.Count + 1, w.Since));
    }

    public void Clear(long parentId) => _wrong.TryRemove(parentId, out _);
}
