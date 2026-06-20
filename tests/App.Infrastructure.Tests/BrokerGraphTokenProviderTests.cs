using System.Net;
using System.Text;
using System.Text.Json;
using LINKK.Infrastructure.Broker;

namespace LINKK.Infrastructure.Tests;

public sealed class BrokerGraphTokenProviderTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest;
        public string? LastBody;
        public string? LastApiKeyHeader;
        public HttpResponseMessage Response = new(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            LastApiKeyHeader = request.Headers.TryGetValues("X-Api-Key", out var v)
                ? string.Join(",", v) : null;
            if (request.Content is not null)
                LastBody = await request.Content.ReadAsStringAsync(ct);
            return Response;
        }
    }

    private static BrokerClient Make(StubHandler h)
        => new(new HttpClient(h), new BrokerOptions { BaseUrl = new Uri("https://broker.test/") });

    [Fact]
    public async Task GetGraphToken_posts_graph_resource_in_body()
    {
        var h = new StubHandler
        {
            Response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"accessToken":"gtoken","expiresOn":"2030-01-01T00:00:00+00:00"}""",
                    Encoding.UTF8, "application/json")
            }
        };
        var tenant = Guid.NewGuid();

        var resp = await Make(h).GetGraphTokenAsync("key99", tenant, default);

        resp.AccessToken.Should().Be("gtoken");
        h.LastApiKeyHeader.Should().Be("key99");
        h.LastRequest!.RequestUri!.AbsolutePath.Should().Be("/token");

        var body = JsonDocument.Parse(h.LastBody!).RootElement;
        body.GetProperty("resource").GetString().Should().Be("https://graph.microsoft.com");
        body.GetProperty("tenantId").GetString().Should().Be(tenant.ToString());
    }

    [Fact]
    public async Task GetGraphToken_maps_401_to_unauthorized_exception()
    {
        var h = new StubHandler { Response = new HttpResponseMessage(HttpStatusCode.Unauthorized) };
        var act = () => Make(h).GetGraphTokenAsync("k", Guid.NewGuid(), default);
        await act.Should().ThrowAsync<BrokerUnauthorizedException>();
    }

    [Fact]
    public async Task GetGraphToken_parses_access_token()
    {
        var h = new StubHandler
        {
            Response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"accessToken":"bearer-xyz","expiresOn":"2031-06-01T00:00:00+00:00"}""",
                    Encoding.UTF8, "application/json")
            }
        };
        var resp = await Make(h).GetGraphTokenAsync("k", Guid.NewGuid(), default);
        resp.AccessToken.Should().Be("bearer-xyz");
        resp.ExpiresOn.Year.Should().Be(2031);
    }
}
