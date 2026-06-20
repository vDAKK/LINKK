namespace LINKK.Application.Audit;

public interface IAuditSigner
{
    /// <summary>Signs the hex digest; returns null if signing is unavailable (e.g. broker offline).</summary>
    Task<AuditSignature?> SignAsync(string digestHex, CancellationToken ct);
}

public sealed record AuditSignature(string Signature, string CertThumbprint, string Algorithm);
