using System.Net;
using System.Text;
using LINKK.Application.Audit;
using LINKK.Infrastructure.Audit;
using LINKK.Infrastructure.Broker;

namespace LINKK.Infrastructure.Tests;

public sealed class BrokerAuditSignerTests
{
    private sealed class StubHandler(HttpResponseMessage resp) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            => Task.FromResult(resp);
    }

    [Fact]
    public async Task Sign_returns_null_when_broker_errors()
    {
        var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.BadGateway));
        var client = new BrokerClient(new HttpClient(handler),
            new BrokerOptions { BaseUrl = new Uri("https://broker.test/") });
        var signer = new BrokerAuditSigner(client, new FixedKeyProvider("k"));

        var sig = await signer.SignAsync("digest", default);
        sig.Should().BeNull();
    }

    [Fact]
    public async Task Sign_parses_broker_signature()
    {
        var json = """{"signature":"AAAB","certThumbprint":"TH","algorithm":"RS256"}""";
        var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
        var client = new BrokerClient(new HttpClient(handler),
            new BrokerOptions { BaseUrl = new Uri("https://broker.test/") });
        var signer = new BrokerAuditSigner(client, new FixedKeyProvider("k"));

        var sig = await signer.SignAsync("digest", default);
        sig.Should().NotBeNull();
        sig!.Signature.Should().Be("AAAB");
        sig.Algorithm.Should().Be("RS256");
    }

    private sealed class FixedKeyProvider(string key) : IApiKeyProvider
    {
        public Task<string?> GetApiKeyAsync(CancellationToken ct) => Task.FromResult<string?>(key);
    }
}
