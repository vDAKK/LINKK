using LINKK.Infrastructure.Broker;
using NSubstitute;

namespace LINKK.Infrastructure.Tests;

public sealed class TenantAuthorizationServiceTests
{
    private static ISecretStore KeyStore(string? key)
    {
        var s = Substitute.For<ISecretStore>();
        s.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(key);
        return s;
    }

    [Fact]
    public async Task StartConsent_opens_browser_with_consent_url()
    {
        var client = Substitute.For<IBrokerClient>();
        client.BuildConsentStartUrl("k", "source", "https://c.sharepoint.com")
            .Returns(new Uri("https://broker.test/consent/start?role=source"));
        var browser = Substitute.For<IBrowserLauncher>();

        var sut = new TenantAuthorizationService(client, KeyStore("k"), browser);
        var ok = await sut.StartConsentAsync("source", "https://c.sharepoint.com", default);

        ok.Should().BeTrue();
        browser.Received().Open(new Uri("https://broker.test/consent/start?role=source"));
    }

    [Fact]
    public async Task StartConsent_returns_false_without_key()
    {
        var sut = new TenantAuthorizationService(
            Substitute.For<IBrokerClient>(), KeyStore(null), Substitute.For<IBrowserLauncher>());
        (await sut.StartConsentAsync("source", "https://c.sharepoint.com", default)).Should().BeFalse();
    }

    [Fact]
    public async Task ResolveAuthorizedTenant_returns_matching_role_latest()
    {
        var older = new BrokerTenant(Guid.NewGuid(), "source", 1);
        var newer = new BrokerTenant(Guid.NewGuid(), "source", 99);
        var other = new BrokerTenant(Guid.NewGuid(), "target", 50);
        var client = Substitute.For<IBrokerClient>();
        client.ListTenantsAsync("k", Arg.Any<CancellationToken>())
            .Returns(new List<BrokerTenant> { older, other, newer });

        var sut = new TenantAuthorizationService(client, KeyStore("k"), Substitute.For<IBrowserLauncher>());
        (await sut.ResolveAuthorizedTenantAsync("source", default)).Should().Be(newer.TenantId);
    }

    [Fact]
    public async Task ResolveAuthorizedTenant_returns_null_when_none_match()
    {
        var client = Substitute.For<IBrokerClient>();
        client.ListTenantsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new List<BrokerTenant>());
        var sut = new TenantAuthorizationService(client, KeyStore("k"), Substitute.For<IBrowserLauncher>());
        (await sut.ResolveAuthorizedTenantAsync("source", default)).Should().BeNull();
    }
}
