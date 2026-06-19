using LINKK.Broker.Data;

namespace LINKK.Broker.Auth;

public sealed class TenantAuthorizer : ITenantAuthorizer
{
    private readonly IBrokerStore _store;
    public TenantAuthorizer(IBrokerStore store) => _store = store;

    public async Task<bool> IsAuthorizedAsync(Guid licenseeId, Guid tenantId, CancellationToken ct)
        => await _store.FindTenantAuthzAsync(licenseeId, tenantId, ct) is not null;
}
