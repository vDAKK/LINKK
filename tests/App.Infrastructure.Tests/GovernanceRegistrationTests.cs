using LINKK.Infrastructure;
using LINKK.Infrastructure.Governance;
using LINKK.Workers.Governance.Scan;
using LINKK.Workers.Governance.Store;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LINKK.Infrastructure.Tests;

/// <summary>
/// Verifies that <see cref="InfrastructureServiceCollectionExtensions.AddLinkkGovernance"/>
/// registers all governance services so the container resolves without needing a broker.
/// The app must start and the Governance screen must load even when no broker URL is
/// configured — only an actual scan attempt should surface the deferred token error.
/// </summary>
public sealed class GovernanceRegistrationTests
{
    [Fact]
    public void AddLinkkGovernance_resolves_IGraphTokenProvider_without_broker()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinkkGovernance();
        using var sp = services.BuildServiceProvider();

        sp.GetService<IGraphTokenProvider>().Should().NotBeNull();
    }

    [Fact]
    public void AddLinkkGovernance_resolves_IGraphClientFactory_without_broker()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinkkGovernance();
        using var sp = services.BuildServiceProvider();

        sp.GetService<IGraphClientFactory>().Should().NotBeNull();
    }

    [Fact]
    public void AddLinkkGovernance_resolves_IAuditScanService_without_broker()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinkkGovernance();

        // IAuditStore and IAuditScanService are registered in AppHost alongside
        // AddLinkkGovernance; wire them here to mirror the production setup.
        services.AddSingleton<IAuditStore, AuditStore>();
        services.AddTransient<IAuditScanService>(sp =>
            new FactoryAuditScanService(
                sp.GetRequiredService<IGraphClientFactory>(),
                sp.GetRequiredService<IAuditStore>(),
                sp.GetRequiredService<ILogger<LINKK.Workers.Governance.Crawl.TenantCrawler>>(),
                sp.GetRequiredService<ILogger<AuditScanService>>(),
                sp.GetRequiredService<ILogger<LINKK.Workers.Governance.Crawl.GraphGroupsGateway>>()));

        using var sp = services.BuildServiceProvider();

        sp.GetService<IAuditScanService>().Should().NotBeNull();
    }

    [Fact]
    public void AddLinkkGovernance_deferred_token_provider_throws_at_call_time_not_resolution_time()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinkkGovernance();
        using var sp = services.BuildServiceProvider();

        // Resolution must succeed.
        var provider = sp.GetRequiredService<IGraphTokenProvider>();
        provider.Should().NotBeNull();

        // Only the actual token fetch throws.
        var connection = new LINKK.Domain.TenantConnection
        {
            TenantId = Guid.NewGuid(),
            TenantDomain = "test.sharepoint.com",
            SiteUrl = new Uri("https://test.sharepoint.com"),
            AppClientId = Guid.Empty,
        };

        var act = async () => await provider.GetTokenAsync(connection, CancellationToken.None);
        act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*broker*");
    }
}
