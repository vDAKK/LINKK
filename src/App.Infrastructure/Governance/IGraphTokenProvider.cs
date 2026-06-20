using LINKK.Domain;

namespace LINKK.Infrastructure.Governance;

public interface IGraphTokenProvider
{
    Task<string> GetTokenAsync(TenantConnection connection, CancellationToken ct);
}
