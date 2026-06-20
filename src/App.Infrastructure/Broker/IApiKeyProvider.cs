namespace LINKK.Infrastructure.Broker;

public interface IApiKeyProvider
{
    Task<string?> GetApiKeyAsync(CancellationToken ct);
}

/// <summary>Reads the broker API key from the platform secret store.</summary>
internal sealed class SecretStoreApiKeyProvider : IApiKeyProvider
{
    private readonly ISecretStore _store;
    private const string KeyName = "brokerApiKey";

    public SecretStoreApiKeyProvider(ISecretStore store) => _store = store;

    public Task<string?> GetApiKeyAsync(CancellationToken ct) =>
        _store.LoadAsync(KeyName, ct);
}
