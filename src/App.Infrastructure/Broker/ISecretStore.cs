namespace LINKK.Infrastructure.Broker;

public interface ISecretStore
{
    Task SaveAsync(string name, string secret, CancellationToken ct);
    Task<string?> LoadAsync(string name, CancellationToken ct);
    Task DeleteAsync(string name, CancellationToken ct);
}
