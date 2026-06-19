namespace LINKK.Domain;

public sealed record TenantConnection
{
    public required Guid TenantId { get; init; }
    public required string TenantDomain { get; init; }
    public required Uri SiteUrl { get; init; }
    public required Guid AppClientId { get; init; }
    public string? CertificateThumbprint { get; init; }
    public string? CertificatePath { get; init; }
    /// <summary>"source" or "target" — drives which broker consent role this
    /// connection maps to. Null for legacy/unset connections.</summary>
    public string? Role { get; init; }
}
