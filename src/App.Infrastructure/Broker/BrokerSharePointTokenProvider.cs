using System.Collections.Concurrent;
using LINKK.Domain;

namespace LINKK.Infrastructure.Broker;

public sealed class BrokerSharePointTokenProvider : ISharePointTokenProvider
{
    private static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(5);

    private readonly IBrokerClient _client;
    private readonly ISecretStore _secrets;
    private readonly string _apiKeyName;
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset ExpiresOn)> _cache = new();

    public BrokerSharePointTokenProvider(IBrokerClient client, ISecretStore secrets, string apiKeyName = "brokerApiKey")
    {
        _client = client;
        _secrets = secrets;
        _apiKeyName = apiKeyName;
    }

    // appClientId is ignored: the broker mints an app-only token with its own
    // server-side credential, so the desktop's per-connection client id is moot.
    public async Task<string> GetSharePointTokenAsync(string spHost, Guid tenantId, Guid appClientId, CancellationToken ct)
    {
        var key = $"{tenantId:D}|{spHost.TrimEnd('/')}";
        if (_cache.TryGetValue(key, out var hit) && hit.ExpiresOn - RefreshSkew > DateTimeOffset.UtcNow)
            return hit.Token;

        var apiKey = await _secrets.LoadAsync(_apiKeyName, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No broker API key configured. Set it in the Connexions tab.");

        var resp = await _client.GetTokenAsync(apiKey, tenantId, spHost.TrimEnd('/'), ct).ConfigureAwait(false);
        _cache[key] = (resp.AccessToken, resp.ExpiresOn);
        return resp.AccessToken;
    }
}
