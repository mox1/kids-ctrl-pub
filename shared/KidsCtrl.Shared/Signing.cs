using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace KidsCtrl.Shared;

public sealed class PolicySignatureException(string message) : Exception(message);

/// <summary>
/// A policy as the server sends it and the agent stores it: the exact JSON bytes plus an ECDSA P-256 signature.
/// The agent verifies it on every load, so an edited copy on disk is rejected.
/// </summary>
public sealed class SignedPolicy
{
    public const string CurrentFormat = "kidsctrl-policy-v1";

    public string Format { get; set; } = CurrentFormat;
    public string KeyId { get; set; } = "";
    public string Payload { get; set; } = "";
    /// <summary>Base64 ECDSA P-256 / SHA-256 signature (IEEE P1363) over <see cref="SignedBytes"/>.</summary>
    public string Signature { get; set; } = "";

    /// <summary>"format\nkeyId\npayload": binding the format and key ID means neither can be swapped.</summary>
    public byte[] SignedBytes() => Encoding.UTF8.GetBytes($"{Format}\n{KeyId}\n{Payload}");

    public string ToJson() => KcJson.Serialize(this);
    public static SignedPolicy Parse(string json) =>
        KcJson.Deserialize<SignedPolicy>(json) ?? throw new PolicySignatureException("Empty policy envelope.");
}

public static class PolicySigning
{
    public static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>The first 16 hex characters of the SHA-256 of the public key.</summary>
    public static string KeyId(ECDsa key) => Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()))[..16].ToLowerInvariant();

    public static string PublicKeyBase64(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    public static ECDsa ImportPublicKey(string base64)
    {
        var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(base64), out _);
        if (key.KeySize != 256) throw new PolicySignatureException("The policy key must be ECDSA P-256.");
        return key;
    }

    public static SignedPolicy Sign(Policy policy, ECDsa key)
    {
        var env = new SignedPolicy
        {
            KeyId = KeyId(key),
            Payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(policy.ToJson())),
        };
        env.Signature = Convert.ToBase64String(key.SignData(env.SignedBytes(), HashAlgorithmName.SHA256));
        return env;
    }

    /// <summary>Checks the signature and returns the policy. Throws <see cref="PolicySignatureException"/> if anything is off.</summary>
    public static Policy Verify(SignedPolicy env, ECDsa publicKey)
    {
        if (env.Format != SignedPolicy.CurrentFormat)
            throw new PolicySignatureException($"Unknown policy format '{env.Format}'.");
        if (!string.Equals(env.KeyId, KeyId(publicKey), StringComparison.Ordinal))
            throw new PolicySignatureException($"The policy was signed with key {env.KeyId}, not this server's key {KeyId(publicKey)}.");
        byte[] sig, payload;
        try
        {
            sig = Convert.FromBase64String(env.Signature);
            payload = Convert.FromBase64String(env.Payload);
        }
        catch (FormatException) { throw new PolicySignatureException("The policy envelope is not valid base64."); }
        if (!publicKey.VerifyData(env.SignedBytes(), sig, HashAlgorithmName.SHA256))
            throw new PolicySignatureException("The policy signature is not valid.");
        try { return Policy.Parse(Encoding.UTF8.GetString(payload)); }
        catch (PolicyFormatException ex) { throw new PolicySignatureException(ex.Message); }
    }
}

/// <summary>
/// Pairing a PC with a server. The parent's page shows a one-time code; the agent uses it to check it is talking to
/// the right server before sending anything, so a self-signed server certificate needs no fingerprint comparison:
///   1. The agent opens TLS to the server (any certificate) and notes the key the server presented.
///   2. It sends a random nonce. The server answers with HMAC(code, key || nonce) for each code it has issued.
///   3. The agent computes the same HMAC with the code the parent typed. A match proves the server knows the code
///      and that the key it saw is the server's own (a machine in the middle would have presented a different key).
///   4. Only then does the agent send the code and pin the key for all later connections.
/// Codes carry 60 random bits and expire after an hour, so the proofs can't be brute-forced in time.
/// </summary>
public static class Pairing
{
    // Crockford base32: no I, L, O, U, so the code survives being read aloud or typed.
    const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromHours(1);

    public static string NewCode()
    {
        var chars = new char[12];
        for (int i = 0; i < chars.Length; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        var s = new string(chars);
        return $"{s[..4]}-{s[4..8]}-{s[8..]}";
    }

    /// <summary>Upper-case, separators dropped, and look-alike letters mapped the Crockford way (O→0, I/L→1).</summary>
    public static string NormalizeCode(string code)
    {
        var sb = new StringBuilder();
        foreach (var ch in code.ToUpperInvariant())
        {
            var c = ch switch { 'O' => '0', 'I' or 'L' => '1', _ => ch };
            if (Alphabet.Contains(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    public static bool LooksLikeCode(string code) => NormalizeCode(code).Length == 12;

    public static byte[] Proof(string code, byte[] serverKeyHash, byte[] nonce)
    {
        var msg = new byte[16 + serverKeyHash.Length + nonce.Length];
        Encoding.ASCII.GetBytes("kidsctrl-pair-v1").CopyTo(msg, 0);
        serverKeyHash.CopyTo(msg, 16);
        nonce.CopyTo(msg, 16 + serverKeyHash.Length);
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(NormalizeCode(code)), msg);
    }

    /// <summary>SHA-256 of the certificate's public key (SubjectPublicKeyInfo). What the agent pins.</summary>
    public static byte[] KeyHash(X509Certificate2 cert) => SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo());

    /// <summary>"AB:CD:..." form, for the screen.</summary>
    public static string Fingerprint(byte[] keyHash) => string.Join(":", keyHash.Select(b => b.ToString("X2")));
}

/// <summary>Device tokens: random, and stored by the server only as a hash.</summary>
public static class Tokens
{
    public static string New() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

/// <summary>
/// Passwords stored as a salted PBKDF2-SHA256 hash: the parent's page password (server settings) and the family's
/// downtime unlock password, whose hash also travels in the signed policy so the PC can check it offline.
/// </summary>
public static class PasswordHash
{
    const int Iterations = 600_000;

    public static string Create(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations) || iterations is < 1 or > 10_000_000) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException) { return false; }
    }
}
