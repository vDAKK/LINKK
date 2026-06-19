using LINKK.Broker.Data;

namespace LINKK.Broker.Auth;

public sealed class ApiKeyAuthenticator : IApiKeyAuthenticator
{
    private readonly IBrokerStore _store;
    public ApiKeyAuthenticator(IBrokerStore store) => _store = store;

    public async Task<Licensee?> AuthenticateAsync(string? apiKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return null;
        return await _store.FindLicenseeByApiKeyHashAsync(ApiKeyHasher.Hash(apiKey), ct);
    }
}
