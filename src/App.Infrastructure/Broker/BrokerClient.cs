using System.Net;
using System.Net.Http.Json;

namespace LINKK.Infrastructure.Broker;

public sealed class BrokerClient : IBrokerClient
{
    private readonly HttpClient _http;
    private readonly BrokerOptions _options;

    public BrokerClient(HttpClient http, BrokerOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<BrokerTokenResponse> GetTokenAsync(string apiKey, Guid tenantId, string spHost, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.BaseUrl, "token"))
        {
            Content = JsonContent.Create(new { tenantId, resource = spHost }),
        };
        req.Headers.Add("X-Api-Key", apiKey);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        ThrowOnError(resp);

        var body = await resp.Content.ReadFromJsonAsync<BrokerTokenResponse>(ct).ConfigureAwait(false)
            ?? throw new BrokerException("Empty token response.");
        return body;
    }

    public async Task<BrokerTokenResponse> GetGraphTokenAsync(string apiKey, Guid tenantId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.BaseUrl, "token"))
        {
            Content = JsonContent.Create(new { tenantId, resource = "https://graph.microsoft.com" }),
        };
        req.Headers.Add("X-Api-Key", apiKey);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        ThrowOnError(resp);

        var body = await resp.Content.ReadFromJsonAsync<BrokerTokenResponse>(ct).ConfigureAwait(false)
            ?? throw new BrokerException("Empty graph token response.");
        return body;
    }

    public async Task<IReadOnlyList<BrokerTenant>> ListTenantsAsync(string apiKey, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(_options.BaseUrl, "tenants"));
        req.Headers.Add("X-Api-Key", apiKey);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        ThrowOnError(resp);

        var body = await resp.Content.ReadFromJsonAsync<List<BrokerTenant>>(ct).ConfigureAwait(false)
            ?? new List<BrokerTenant>();
        return body;
    }

    public Uri BuildConsentStartUrl(string apiKey, string role, string spHost)
    {
        // A browser navigation cannot set request headers, so the API key is
        // passed as a query arg. This exposes it in browser history AND
        // server/proxy request logs — accepted for slice 1, to be replaced
        // by a one-time consent ticket in a later slice.
        var q = $"consent/start?role={Uri.EscapeDataString(role)}&host={Uri.EscapeDataString(spHost)}&apiKey={Uri.EscapeDataString(apiKey)}";
        return new Uri(_options.BaseUrl, q);
    }

    public async Task<BrokerSignResponse> SignAuditAsync(string apiKey, string digest, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.BaseUrl, "audit/sign"))
        {
            Content = JsonContent.Create(new { digest }),
        };
        req.Headers.Add("X-Api-Key", apiKey);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        ThrowOnError(resp);

        return await resp.Content.ReadFromJsonAsync<BrokerSignResponse>(ct).ConfigureAwait(false)
            ?? throw new BrokerException("Empty sign response.");
    }

    private static void ThrowOnError(HttpResponseMessage resp)
    {
        if (resp.IsSuccessStatusCode) return;
        throw resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new BrokerUnauthorizedException(),
            HttpStatusCode.Forbidden => new BrokerTenantNotAuthorizedException(),
            _ => new BrokerException($"Broker call failed: {(int)resp.StatusCode} {resp.ReasonPhrase}"),
        };
    }
}
