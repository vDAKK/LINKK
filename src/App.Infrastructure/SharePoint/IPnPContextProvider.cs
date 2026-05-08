using LINKK.Domain;
using PnP.Core.Services;

namespace LINKK.Infrastructure.SharePoint;

public interface IPnPContextProvider
{
    /// <summary>
    /// Returns a cached PnPContext for the given connection, or creates a new one
    /// (which will trigger interactive auth on first use).
    /// </summary>
    Task<PnPContext> GetOrCreateAsync(TenantConnection connection, CancellationToken cancellationToken);

    Task DisconnectAsync(TenantConnection connection);
}
