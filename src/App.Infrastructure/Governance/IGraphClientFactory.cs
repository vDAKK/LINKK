using LINKK.Domain;
using Microsoft.Graph;

namespace LINKK.Infrastructure.Governance;

public interface IGraphClientFactory
{
    Task<GraphServiceClient> CreateAsync(TenantConnection connection, CancellationToken ct);
}
