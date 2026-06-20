namespace LINKK.Infrastructure.Broker;

public interface IBrokerClient
{
    Task<BrokerTokenResponse> GetTokenAsync(string apiKey, Guid tenantId, string spHost, CancellationToken ct);
    Task<BrokerTokenResponse> GetGraphTokenAsync(string apiKey, Guid tenantId, CancellationToken ct);
    Task<IReadOnlyList<BrokerTenant>> ListTenantsAsync(string apiKey, CancellationToken ct);
    Uri BuildConsentStartUrl(string apiKey, string role, string spHost);
    Task<BrokerSignResponse> SignAuditAsync(string apiKey, string digest, CancellationToken ct);
}
