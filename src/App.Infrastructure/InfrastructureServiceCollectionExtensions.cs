using LINKK.Application.Audit;
using LINKK.Application.Jobs;
using LINKK.Application.Throttling;
using LINKK.Infrastructure.Auth;
using LINKK.Infrastructure.Governance;
using LINKK.Infrastructure.Persistence;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PnP.Core.Auth;
using PnP.Core.Services.Builder.Configuration;

namespace LINKK.Infrastructure;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddLinkkInfrastructure(this IServiceCollection services)
    {
        services.AddSingleton<ISqliteConnectionFactory>(sp =>
            new SqliteConnectionFactory(
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SqliteConnectionFactory>>()));

        services.AddSingleton<IJobStore, SqliteJobStore>();

        // Resumable migration plan. The engine is a singleton because it holds
        // the in-memory pause requests keyed by job id — a scoped instance would
        // lose a pause the moment the ViewModel resolved a new one.
        services.AddSingleton<LINKK.Application.Jobs.Engine.IMigrationStepStore, SqliteMigrationStepStore>();
        services.AddSingleton<LINKK.Application.Jobs.Engine.IMigrationEngine,
            LINKK.Application.Jobs.Engine.MigrationEngine>();

        services.AddSingleton<IAuditTrail>(sp =>
            new SqliteAuditTrail(
                sp.GetRequiredService<ISqliteConnectionFactory>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SqliteAuditTrail>>(),
                sp.GetService<IAuditSigner>()));
        services.AddSingleton<IConnectionStore, JsonConnectionStore>();
        services.AddSingleton<IAuthProvider, MsalAuthProvider>();
        services.AddSingleton<IThrottlingGovernor>(_ => new ThrottlingGovernor(initialRequestsPerSecond: 10));

        services.AddPnPCore(options =>
        {
            options.PnPContext.GraphFirst = true;
            options.DisableTelemetry = true;
        });
        services.AddPnPCoreAuthentication();

        services.AddSingleton<IPnPContextProvider, PnPContextProvider>();

        return services;
    }

    public static IServiceCollection AddLinkkBroker(this IServiceCollection services, Uri brokerBaseUrl)
    {
        services.AddSingleton(new LINKK.Infrastructure.Broker.BrokerOptions { BaseUrl = brokerBaseUrl });

        services.AddHttpClient<LINKK.Infrastructure.Broker.IBrokerClient, LINKK.Infrastructure.Broker.BrokerClient>();

        services.AddSingleton<LINKK.Infrastructure.Broker.ISecretStore>(_ =>
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LINKK", "secrets");
            return OperatingSystem.IsWindows()
                ? new LINKK.Infrastructure.Broker.DpapiSecretStore(dir)
                : new LINKK.Infrastructure.Broker.FileSecretStore(dir);
        });

        services.AddSingleton<LINKK.Domain.ISharePointTokenProvider,
            LINKK.Infrastructure.Broker.BrokerSharePointTokenProvider>();

        services.AddSingleton<LINKK.Infrastructure.Broker.IApiKeyProvider,
            LINKK.Infrastructure.Broker.SecretStoreApiKeyProvider>();

        services.AddSingleton<LINKK.Application.Audit.IAuditSigner,
            LINKK.Infrastructure.Audit.BrokerAuditSigner>();

        return services;
    }

    public static IServiceCollection AddLinkkGovernance(this IServiceCollection services)
    {
        services.AddSingleton<IAuditSqliteConnectionFactory>(sp =>
            new AuditSqliteConnectionFactory(
                sp.GetRequiredService<ILogger<AuditSqliteConnectionFactory>>()));

        // Register a deferred provider that fails at call time (not resolution time).
        // The container resolves cleanly so the app starts and the Governance screen loads.
        // To enable real tenant scans, the host must register the broker dependencies AND
        // explicitly register BrokerGraphTokenProvider as IGraphTokenProvider (e.g.
        // services.AddLinkkBroker(url); services.AddSingleton<IGraphTokenProvider, BrokerGraphTokenProvider>();)
        // because AddLinkkBroker alone does NOT register IGraphTokenProvider, so the Deferred provider
        // would otherwise keep winning (last-wins in Microsoft.Extensions.DependencyInjection).
        services.AddSingleton<IGraphTokenProvider, DeferredGraphTokenProvider>();
        services.AddSingleton<IGraphClientFactory, GraphClientFactory>();

        return services;
    }
}
