using System.Net;
using System.Text;
using LINKK.Infrastructure.Broker;

namespace LINKK.Infrastructure.Tests;

public sealed class BrokerClientTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest;
        public HttpResponseMessage Response = new(HttpStatusCode.OK);
        public string? LastApiKeyHeader;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            LastApiKeyHeader = request.Headers.TryGetValues("X-Api-Key", out var v)
                ? string.Join(",", v) : null;
            if (request.Content is not null) await request.Content.ReadAsStringAsync(ct);
            return Response;
        }
    }

    private static BrokerClient Make(StubHandler h)
        => new(new HttpClient(h), new BrokerOptions { BaseUrl = new Uri("https://broker.test/") });

    [Fact]
    public async Task GetToken_posts_apikey_and_parses_response()
    {
        var h = new StubHandler
        {
            Response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"accessToken":"abc","expiresOn":"2030-01-01T00:00:00+00:00"}""",
                    Encoding.UTF8, "application/json")
            }
        };
        var tenant = Guid.NewGuid();
        var resp = await Make(h).GetTokenAsync("key1", tenant, "https://c.sharepoint.com", default);

        resp.AccessToken.Should().Be("abc");
        h.LastApiKeyHeader.Should().Be("key1");
        h.LastRequest!.RequestUri!.AbsolutePath.Should().Be("/token");
    }

    [Fact]
    public async Task GetToken_maps_401_to_unauthorized_exception()
    {
        var h = new StubHandler { Response = new HttpResponseMessage(HttpStatusCode.Unauthorized) };
        var act = () => Make(h).GetTokenAsync("k", Guid.NewGuid(), "https://c.sharepoint.com", default);
        await act.Should().ThrowAsync<BrokerUnauthorizedException>();
    }

    [Fact]
    public async Task GetToken_maps_403_to_tenant_not_authorized()
    {
        var h = new StubHandler
        {
            Response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":"tenant_not_authorized"}""", Encoding.UTF8, "application/json")
            }
        };
        var act = () => Make(h).GetTokenAsync("k", Guid.NewGuid(), "https://c.sharepoint.com", default);
        await act.Should().ThrowAsync<BrokerTenantNotAuthorizedException>();
    }

    [Fact]
    public async Task ListTenants_parses_array()
    {
        var t = Guid.NewGuid();
        var h = new StubHandler
        {
            Response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""[{"tenantId":"{{t}}","role":"source","consentedAtUnix":5}]""",
                    Encoding.UTF8, "application/json")
            }
        };
        var list = await Make(h).ListTenantsAsync("k", default);
        list.Should().ContainSingle();
        list[0].TenantId.Should().Be(t);
        list[0].Role.Should().Be("source");
    }

    [Fact]
    public void BuildConsentStartUrl_includes_role_host_and_base()
    {
        var url = Make(new StubHandler()).BuildConsentStartUrl("k", "target", "https://c.sharepoint.com");
        url.AbsoluteUri.Should().StartWith("https://broker.test/consent/start");
        url.Query.Should().Contain("role=target");
        url.Query.Should().Contain("host=https%3A%2F%2Fc.sharepoint.com");
    }
}
