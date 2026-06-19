namespace LINKK.Infrastructure.Broker;

public interface IBrowserLauncher
{
    void Open(Uri url);
}

public sealed class TenantAuthorizationService
{
    private readonly IBrokerClient _client;
    private readonly ISecretStore _secrets;
    private readonly IBrowserLauncher _browser;
    private readonly string _apiKeyName;

    public TenantAuthorizationService(
        IBrokerClient client, ISecretStore secrets, IBrowserLauncher browser, string apiKeyName = "brokerApiKey")
    {
        _client = client;
        _secrets = secrets;
        _browser = browser;
        _apiKeyName = apiKeyName;
    }

    public async Task<bool> StartConsentAsync(string role, string spHost, CancellationToken ct)
    {
        var apiKey = await _secrets.LoadAsync(_apiKeyName, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey)) return false;

        var url = _client.BuildConsentStartUrl(apiKey, role, spHost);
        _browser.Open(url);
        return true;
    }

    public async Task<Guid?> ResolveAuthorizedTenantAsync(string role, CancellationToken ct)
    {
        var apiKey = await _secrets.LoadAsync(_apiKeyName, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        var tenants = await _client.ListTenantsAsync(apiKey, ct).ConfigureAwait(false);
        return tenants
            .Where(t => string.Equals(t.Role, role, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.ConsentedAtUnix)
            .Select(t => (Guid?)t.TenantId)
            .FirstOrDefault();
    }
}
