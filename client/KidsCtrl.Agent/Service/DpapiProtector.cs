using System.Security.Cryptography;
using KidsCtrl.Agent.Core;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// DPAPI under the service's own account (SYSTEM), so only SYSTEM code can unprotect the token. Machine scope would let any
/// local process decrypt a copied blob. The fixed entropy ties the blob to KidsCtrl, and agent.db itself is readable only
/// by SYSTEM and administrators.
/// </summary>
public sealed class DpapiProtector : ISecretProtector
{
    static readonly byte[] Entropy = "KidsCtrl.Agent.token.v1"u8.ToArray();

    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] data)
    {
        try { return ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException)
        {
            // A machine-scope token. The engine re-saves it at start in user scope.
            return ProtectedData.Unprotect(data, Entropy, DataProtectionScope.LocalMachine);
        }
    }
}
