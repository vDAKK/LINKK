namespace LINKK.Broker.Auth;

public interface ITenantAuthorizer
{
    Task<bool> IsAuthorizedAsync(Guid licenseeId, Guid tenantId, CancellationToken ct);
}
