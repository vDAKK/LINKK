using LINKK.Infrastructure.Broker;
using NSubstitute;

namespace LINKK.Infrastructure.Tests;

public sealed class BrokerSharePointTokenProviderTests
{
    private static ISecretStore KeyStore(string? key)
    {
        var s = Substitute.For<ISecretStore>();
        s.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(key);
        return s;
    }

    [Fact]
    public async Task Fetches_token_from_broker_with_stored_key()
    {
        var client = Substitute.For<IBrokerClient>();
        var tenant = Guid.NewGuid();
        client.GetTokenAsync("api-key", tenant, "https://c.sharepoint.com", Arg.Any<CancellationToken>())
            .Returns(new BrokerTokenResponse("tok", DateTimeOffset.UtcNow.AddHours(1)));

        var sut = new BrokerSharePointTokenProvider(client, KeyStore("api-key"));
        var token = await sut.GetSharePointTokenAsync("https://c.sharepoint.com", tenant, Guid.Empty, default);

        token.Should().Be("tok");
    }

    [Fact]
    public async Task Caches_token_within_validity_window()
    {
        var client = Substitute.For<IBrokerClient>();
        var tenant = Guid.NewGuid();
        client.GetTokenAsync(Arg.Any<string>(), tenant, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new BrokerTokenResponse("tok", DateTimeOffset.UtcNow.AddHours(1)));

        var sut = new BrokerSharePointTokenProvider(client, KeyStore("k"));
        await sut.GetSharePointTokenAsync("https://c.sharepoint.com", tenant, Guid.Empty, default);
        await sut.GetSharePointTokenAsync("https://c.sharepoint.com", tenant, Guid.Empty, default);

        await client.Received(1).GetTokenAsync(
            Arg.Any<string>(), tenant, "https://c.sharepoint.com", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Throws_when_no_api_key_configured()
    {
        var sut = new BrokerSharePointTokenProvider(Substitute.For<IBrokerClient>(), KeyStore(null));
        var act = () => sut.GetSharePointTokenAsync("https://c.sharepoint.com", Guid.NewGuid(), Guid.Empty, default);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
