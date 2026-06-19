namespace LINKK.Broker.Data;

public interface IBrokerStore
{
    Task<Licensee?> FindLicenseeByApiKeyHashAsync(string hash, CancellationToken ct);
    Task UpsertTenantAuthzAsync(Guid licenseeId, Guid tenantId, string role, long consentedAtUnix, CancellationToken ct);
    Task<TenantAuthz?> FindTenantAuthzAsync(Guid licenseeId, Guid tenantId, CancellationToken ct);
    Task<IReadOnlyList<TenantAuthz>> ListTenantAuthzAsync(Guid licenseeId, CancellationToken ct);
    Task RevokeTenantAuthzAsync(Guid licenseeId, Guid tenantId, long revokedAtUnix, CancellationToken ct);
    Task AddMintAuditAsync(MintAuditEntry entry, CancellationToken ct);
}
