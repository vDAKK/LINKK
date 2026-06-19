using LINKK.Domain;
using LINKK.Infrastructure;
using LINKK.Infrastructure.Broker;
using Microsoft.Extensions.DependencyInjection;

namespace LINKK.Infrastructure.Tests;

public sealed class BrokerRegistrationTests
{
    [Fact]
    public void AddLinkkBroker_resolves_token_provider_and_client()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinkkBroker(new Uri("https://broker.test/"));
        var sp = services.BuildServiceProvider();

        sp.GetService<IBrokerClient>().Should().NotBeNull();
        sp.GetService<ISecretStore>().Should().NotBeNull();
        sp.GetService<ISharePointTokenProvider>().Should().BeOfType<BrokerSharePointTokenProvider>();
    }

    [Fact]
    public void TenantConnection_supports_role()
    {
        var c = new TenantConnection
        {
            TenantId = Guid.NewGuid(),
            TenantDomain = "c.sharepoint.com",
            SiteUrl = new Uri("https://c.sharepoint.com"),
            AppClientId = Guid.Empty,
            Role = "source",
        };
        c.Role.Should().Be("source");
    }
}
