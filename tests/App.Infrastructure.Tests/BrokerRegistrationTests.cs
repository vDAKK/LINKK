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
    public void Infrastructure_plus_broker_resolves_broker_as_sharepoint_token_provider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinkkInfrastructure();
        services.AddLinkkBroker(new Uri("https://broker.test/"));
        // Assert on the last ServiceDescriptor so we don't need to build the
        // full DI graph (AddLinkkInfrastructure pulls PnP.Core which requires
        // real config in a test context).
        var last = services
            .Where(d => d.ServiceType == typeof(LINKK.Domain.ISharePointTokenProvider))
            .Last();
        last.ImplementationType.Should().Be<LINKK.Infrastructure.Broker.BrokerSharePointTokenProvider>();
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
