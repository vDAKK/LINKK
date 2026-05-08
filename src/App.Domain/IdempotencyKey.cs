using System.Security.Cryptography;
using System.Text;

namespace LINKK.Domain;

public readonly record struct IdempotencyKey(string Value)
{
    public override string ToString() => Value;

    public static IdempotencyKey Compute(
        Guid sourceTenantId,
        string sourceArtifactId,
        Guid targetSiteId,
        ArtifactKind kind,
        string scopeFingerprint)
    {
        var input = string.Join(
            '|',
            sourceTenantId.ToString("N"),
            sourceArtifactId,
            targetSiteId.ToString("N"),
            kind.ToString(),
            scopeFingerprint);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return new IdempotencyKey(Convert.ToHexString(hash));
    }
}
