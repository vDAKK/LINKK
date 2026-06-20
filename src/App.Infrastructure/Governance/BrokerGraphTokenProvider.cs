using LINKK.Domain;
using LINKK.Infrastructure.Broker;

namespace LINKK.Infrastructure.Governance;

/// <summary>
/// Acquires a Graph bearer token from the LINKK broker using the stored API key.
/// Throws <see cref="InvalidOperationException"/> if the API key is not configured.
/// </summary>
public sealed class BrokerGraphTokenProvider : IGraphTokenProvider
{
    private readonly IBrokerClient _broker;
    private readonly IApiKeyProvider _apiKeys;

    public BrokerGraphTokenProvider(IBrokerClient broker, IApiKeyProvider apiKeys)
    {
        _broker = broker;
        _apiKeys = apiKeys;
    }

    public async Task<string> GetTokenAsync(TenantConnection connection, CancellationToken ct)
    {
        var apiKey = await _apiKeys.GetApiKeyAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(apiKey))
            throw new InvalidOperationException(
                "Graph token unavailable — admin consent / API key not configured.");

        var response = await _broker.GetGraphTokenAsync(apiKey, connection.TenantId, ct)
            .ConfigureAwait(false);
        return response.AccessToken;
    }
}
