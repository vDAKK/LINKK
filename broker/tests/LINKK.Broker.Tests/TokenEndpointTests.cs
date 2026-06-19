using System.Net;
using System.Net.Http.Json;
using LINKK.Broker.Contracts;
using LINKK.Broker.Tokens;
using NSubstitute;

namespace LINKK.Broker.Tests;

public sealed class TokenEndpointTests : IClassFixture<BrokerAppFactory>
{
    private readonly BrokerAppFactory _f;
    public TokenEndpointTests(BrokerAppFactory f) => _f = f;

    private HttpClient ClientWithKey(string? key)
    {
        var c = _f.CreateClient();
        if (key is not null) c.DefaultRequestHeaders.Add("X-Api-Key", key);
        return c;
    }

    [Fact]
    public async Task Missing_key_returns_401()
    {
        var resp = await ClientWithKey(null).PostAsJsonAsync("/token",
            new TokenRequest(Guid.NewGuid(), "https://c.sharepoint.com"));
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Unauthorized_tenant_returns_403()
    {
        var resp = await ClientWithKey(BrokerAppFactory.ApiKey).PostAsJsonAsync("/token",
            new TokenRequest(Guid.NewGuid(), "https://c.sharepoint.com"));
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("tenant_not_authorized");
    }

    [Fact]
    public async Task Authorized_tenant_returns_token()
    {
        var tenant = Guid.NewGuid();
        _f.Authorize(tenant);
        _f.Acquirer.AcquireAsync(tenant, "https://c.sharepoint.com/.default", Arg.Any<CancellationToken>())
            .Returns(new MintedToken("the-token", DateTimeOffset.UnixEpoch.AddHours(1)));

        var resp = await ClientWithKey(BrokerAppFactory.ApiKey).PostAsJsonAsync("/token",
            new TokenRequest(tenant, "https://c.sharepoint.com"));

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<TokenResponse>();
        body!.AccessToken.Should().Be("the-token");
    }

    [Fact]
    public async Task Mint_failure_returns_502()
    {
        var tenant = Guid.NewGuid();
        _f.Authorize(tenant);
        _f.Acquirer.AcquireAsync(tenant, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<MintedToken>(_ => throw new InvalidOperationException("AADSTS700016"));

        var resp = await ClientWithKey(BrokerAppFactory.ApiKey).PostAsJsonAsync("/token",
            new TokenRequest(tenant, "https://c.sharepoint.com"));

        resp.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }
}
