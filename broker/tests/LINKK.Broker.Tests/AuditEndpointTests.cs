using System.Net;
using System.Net.Http.Json;

namespace LINKK.Broker.Tests;

public sealed class AuditEndpointTests : IClassFixture<BrokerAppFactory>
{
    private readonly BrokerAppFactory _factory;
    public AuditEndpointTests(BrokerAppFactory factory) => _factory = factory;

    [Fact]
    public async Task Sign_returns_signature_for_valid_key()
    {
        var client = _factory.CreateClient();
        var req = new HttpRequestMessage(HttpMethod.Post, "/audit/sign")
        {
            Content = JsonContent.Create(new { digest = "abc123" }),
        };
        req.Headers.Add("X-Api-Key", BrokerAppFactory.ApiKey);

        var resp = await client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await resp.Content.ReadFromJsonAsync<SignResponseDto>();
        body!.Signature.Should().NotBeNullOrEmpty();
        body.Algorithm.Should().Be("RS256");
    }

    [Fact]
    public async Task Sign_rejects_missing_key()
    {
        var client = _factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/audit/sign", new { digest = "abc" });
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private sealed record SignResponseDto(string Signature, string CertThumbprint, string Algorithm);
}
