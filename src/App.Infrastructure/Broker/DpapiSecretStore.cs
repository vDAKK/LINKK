using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace LINKK.Infrastructure.Broker;

/// <summary>Windows-only: per-user DPAPI encryption at rest.</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretStore : FileSecretStore
{
    public DpapiSecretStore(string directory) : base(directory) { }

    public override async Task SaveAsync(string name, string secret, CancellationToken ct)
    {
        var protectedBytes = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(secret), optionalEntropy: null, DataProtectionScope.CurrentUser);
        // Store the protected blob via the base writer (base64 of the cipher).
        await base.SaveAsync(name, Convert.ToBase64String(protectedBytes), ct).ConfigureAwait(false);
    }

    public override async Task<string?> LoadAsync(string name, CancellationToken ct)
    {
        var stored = await base.LoadAsync(name, ct).ConfigureAwait(false);
        if (stored is null) return null;
        var cipher = Convert.FromBase64String(stored);
        var plain = ProtectedData.Unprotect(cipher, optionalEntropy: null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plain);
    }
}
