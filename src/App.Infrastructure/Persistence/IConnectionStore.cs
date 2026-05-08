using LINKK.Domain;

namespace LINKK.Infrastructure.Persistence;

/// <summary>
/// Persists the user's last-used source/target connection inputs in a small JSON file
/// under %LocalAppData%/LINKK so they don't have to re-type them every session.
/// </summary>
public interface IConnectionStore
{
    Task<StoredConnections?> LoadAsync(CancellationToken cancellationToken);

    Task SaveAsync(StoredConnections connections, CancellationToken cancellationToken);
}

public sealed record StoredConnections
{
    public TenantConnection? Source { get; init; }
    public TenantConnection? Target { get; init; }
}
