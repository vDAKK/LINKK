namespace LINKK.Broker.Data;

public sealed record Licensee(Guid Id, string Name, string Status, long CreatedAtUnix);

public sealed record TenantAuthz(
    Guid LicenseeId, Guid TenantId, string Role, long ConsentedAtUnix, long? RevokedAtUnix);

public sealed record MintAuditEntry(
    Guid Id, Guid LicenseeId, Guid TenantId, string Resource, long AtUnix);
