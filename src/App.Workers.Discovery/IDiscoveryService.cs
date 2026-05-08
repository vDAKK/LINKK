using LINKK.Domain;

namespace LINKK.Workers.Discovery;

public interface IDiscoveryService
{
    /// <summary>
    /// Test the connection by acquiring a token and making one Graph/SharePoint call.
    /// Returns the resolved web title on success.
    /// </summary>
    Task<string> ProbeConnectionAsync(TenantConnection connection, CancellationToken cancellationToken);

    /// <summary>
    /// Enumerate the lists and libraries on the site root web for the given connection.
    /// </summary>
    Task<IReadOnlyList<DiscoveredItem>> EnumerateListsAsync(TenantConnection connection, CancellationToken cancellationToken);

    /// <summary>
    /// Enumerate the site columns + content types defined on the source web.
    /// </summary>
    Task<IReadOnlyList<DiscoveredItem>> EnumerateSchemaAsync(TenantConnection connection, CancellationToken cancellationToken);
}
