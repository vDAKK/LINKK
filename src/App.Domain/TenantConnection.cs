namespace LINKK.Domain;

public sealed record TenantConnection
{
    public required Guid TenantId { get; init; }
    public required string TenantDomain { get; init; }
    public required Uri SiteUrl { get; init; }
    public required Guid AppClientId { get; init; }
    public string? CertificateThumbprint { get; init; }
    public string? CertificatePath { get; init; }
}
