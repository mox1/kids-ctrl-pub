using System.Security.Cryptography.X509Certificates;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Core;

/// <summary>
/// Whose setups KidsCtrl runs to update itself (DESIGN.md §5, "Updating KidsCtrl on a PC"): an embedded Authenticode
/// signature that Windows trusts, by one of <see cref="Publishers"/>. A publisher is a name, not a certificate, because
/// Azure Artifact Signing issues a new certificate every day.
/// </summary>
public static class UpdateSignature
{
    /// <summary>
    /// DnPattern fields: every field given must match the signer's. Keep the old publisher next to a new one for a
    /// release, so that PCs on the old one take the update. build.sh stops when the setup's signer matches none of them.
    /// Azure Artifact Signing's. The built-in rule "kidsctrlFiles" (builtin-rules.json) names the same signers.
    /// </summary>
    public static readonly string[] Publishers = ["CN=James Tyra, O=James Tyra, L=Blaine, S=mn, C=US"];

    /// <summary>
    /// Null when KidsCtrl can run the setup, else why not. <paramref name="status"/> and <paramref name="kind"/> are
    /// WinVerifyTrust's verdict ("Valid", "Embedded"). <paramref name="who"/> names <paramref name="publishers"/> in the answer.
    /// </summary>
    public static string? Refusal(string status, string? kind, X509Certificate2? signer, IReadOnlyList<string>? publishers = null, string who = "KidsCtrl's publisher")
    {
        var by = signer is null ? "" : $", signed by {signer.Subject}";
        if (status == "NotSigned") return "it isn't signed";
        if (status != "Valid" || signer is null) return $"Windows doesn't trust its signature ({status}{by})";
        if (kind != "Embedded") return $"it has no signature of its own ({kind}{by})";
        var name = CertName.FromCertificate(signer);
        return (publishers ?? Publishers).Any(p => DnPattern.Matches(name, p)) ? null : $"it is signed by {signer.Subject}, not by {who}";
    }
}
