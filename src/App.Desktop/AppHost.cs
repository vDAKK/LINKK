using LINKK.Desktop.ViewModels;
using LINKK.Desktop.Views;
using LINKK.Infrastructure;
using LINKK.Infrastructure.Governance;
using LINKK.Workers.Discovery;
using LINKK.Workers.Discovery.Assessment;
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Scan;
using LINKK.Workers.Governance.Store;
using LINKK.Workers.Identity;
using LINKK.Workers.MigrationApi.ListCopy;
using LINKK.Workers.MigrationApi.SiteSchema;
using LINKK.Workers.Permissions;
using LINKK.Workers.PowerPlatform;
using LINKK.Workers.Provisioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace LINKK.Desktop;

internal static class AppHost
{
    private static IHost? _host;

    public static IServiceProvider Services =>
        _host?.Services ?? throw new InvalidOperationException("AppHost not initialized.");

    public static IHost Build()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var logsDir = Path.Combine(localAppData, "LINKK", "logs");
        Directory.CreateDirectory(logsDir);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.FromLogContext()
            .WriteTo.Console()
            .WriteTo.File(
                Path.Combine(logsDir, "linkk-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14)
            .CreateLogger();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSerilog(Log.Logger, dispose: true);

        builder.Services.AddLinkkInfrastructure();
        builder.Services.AddLinkkGovernance();

        // Delegated SharePoint auth — "ShareGate without the broker". One
        // multi-tenant public-client app reg (no secret/cert), created once.
        // On any tenant where the operator has a service/admin account it's
        // just sign-in + consent; tokens are then cached in-process. The
        // broker spine (LINKK.Infrastructure.Broker.*) stays in the tree but
        // is no longer wired — kept for a future SaaS/app-only mode.
        const string DelegatedClientId = "553e7ce4-1c33-4dcb-b23a-550498d43ce1";
        builder.Services.AddSingleton<LINKK.Domain.ISharePointTokenProvider>(sp =>
            new LINKK.Infrastructure.SharePoint.DelegatedSharePointTokenProvider(
                DelegatedClientId,
                sp.GetRequiredService<ILogger<LINKK.Infrastructure.SharePoint.DelegatedSharePointTokenProvider>>()));

        // Governance: audit store + per-scan service factory.
        // IAuditScanService is not a singleton because it needs a TenantConnection
        // at call time. Instead it is built transiently via a factory delegate that
        // resolves gateways from a per-scan GraphServiceClient.
        builder.Services.AddSingleton<IAuditStore, AuditStore>();
        builder.Services.AddTransient<IAuditScanService>(sp =>
        {
            var clientFactory = sp.GetRequiredService<IGraphClientFactory>();
            var store = sp.GetRequiredService<IAuditStore>();
            var crawlerLogger = sp.GetRequiredService<ILogger<TenantCrawler>>();
            var scanLogger = sp.GetRequiredService<ILogger<AuditScanService>>();

            // The gateways and crawler are built lazily at first RunScanAsync call
            // by the factory-backed IAuditScanService wrapper below.
            return new FactoryAuditScanService(clientFactory, store, crawlerLogger, scanLogger);
        });

        // ListCopyService falls back to direct REST POST against
        // AddValidateUpdateItemUsingPath when PnP.Core's dictionary-add
        // serialiser trips on the AutoIndexed-not-loaded bug. The fallback
        // uses IHttpClientFactory rather than holding its own HttpClient
        // so the runtime pools sockets correctly.
        builder.Services.AddHttpClient();

        // Worker services
        builder.Services.AddSingleton<IDiscoveryService, DiscoveryService>();
        builder.Services.AddSingleton<IAssessmentService, AssessmentService>();
        builder.Services.AddSingleton<IMigrabilityAuditService, MigrabilityAuditService>();
        builder.Services.AddSingleton<TargetSchemaProvisioner>();
        builder.Services.AddSingleton<IListCopyService, ListCopyService>();
        builder.Services.AddSingleton<ISourceItemBrowser, SourceItemBrowser>();
        builder.Services.AddSingleton<IListDependencyAnalyzer, ListDependencyAnalyzer>();
        builder.Services.AddSingleton<IMultiListCopyService, MultiListCopyService>();
        builder.Services.AddSingleton<ISiteSchemaCopyService, SiteSchemaCopyService>();
        builder.Services.AddSingleton<ISitePagesCopyService, SitePagesCopyService>();
        builder.Services.AddSingleton<IPermissionsCopyService, PermissionsCopyService>();
        builder.Services.AddSingleton<IMappingService, MappingService>();
        builder.Services.AddSingleton<ISiteProvisioner, SiteProvisioner>();

        // Power Platform POC services (auth + discovery — solution export +
        // SP-ref scan). MSAL token cache lives on the singleton.
        // PowerPlatformAuth provides IPowerPlatformAuth (BAP/PowerApps/Graph +
        // the PP tab's own SP browsing) on its own first-party clientId.
        // SharePoint migration tokens (ISharePointTokenProvider) come from the
        // DelegatedSharePointTokenProvider registered above.
        builder.Services.AddSingleton<PowerPlatformAuth>();
        builder.Services.AddSingleton<IPowerPlatformAuth>(sp => sp.GetRequiredService<PowerPlatformAuth>());
        builder.Services.AddSingleton<IPowerPlatformDiscoveryService, PowerPlatformDiscoveryService>();
        // Power Apps customized SharePoint form detector — scans the source
        // tenant's envs for FormApps bound to lists on the active source
        // site so the migration grid can surface a per-list badge + a
        // "migrate / strip" picker. Stateless beyond the singleton auth
        // cache, so it lives as a singleton too.
        builder.Services.AddSingleton<ICustomFormDetector, CustomFormDetector>();
        // Custom-form migrator — wired into the post-list-copy step.
        // Full pipeline (export source msapp → rewrite SP DataSources →
        // publish on target env → re-link target list). Depends on the
        // MsappRewriter for the heavy lifting of the .msapp internals.
        builder.Services.AddSingleton<IMsappRewriter, MsappRewriter>();
        builder.Services.AddSingleton<ICustomFormMigrator, CustomFormMigrator>();

        // ViewModels
        builder.Services.AddSingleton<ShellViewModel>();
        builder.Services.AddSingleton<HomeViewModel>();
        builder.Services.AddSingleton<AuditViewModel>();
        builder.Services.AddSingleton<AuditTrailViewModel>();
        builder.Services.AddSingleton<IndustrialisationViewModel>();
        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddSingleton<ConnectionViewModel>();
        builder.Services.AddSingleton<DiscoveryViewModel>();
        builder.Services.AddSingleton<AssessmentViewModel>();
        builder.Services.AddSingleton<MappingsViewModel>();
        builder.Services.AddSingleton<MigrationViewModel>();
        builder.Services.AddSingleton<JobHistoryViewModel>();
        builder.Services.AddSingleton<PowerPlatformViewModel>();
        // Standalone custom-form migration view — reuses the same Power
        // Platform discovery + form detector/migrator as the integrated
        // wizard, but has its own pickers so users don't have to set up
        // tenant connections to migrate a single form.
        builder.Services.AddSingleton<CustomFormMigrationViewModel>();

        // Window factory
        builder.Services.AddSingleton<MainWindow>();

        _host = builder.Build();
        _host.Start();
        return _host;
    }

    public static async Task ShutdownAsync()
    {
        if (_host is null)
        {
            return;
        }
        try
        {
            await _host.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
            // best-effort
        }
        _host.Dispose();
        await Log.CloseAndFlushAsync().ConfigureAwait(false);
        _host = null;
    }
}

/// <summary>
/// Wraps <see cref="AuditScanService"/> with late-bound gateway construction:
/// a <see cref="Microsoft.Graph.GraphServiceClient"/> (and its gateways) is built per scan
/// from the <see cref="IGraphClientFactory"/> using the connection supplied at
/// call time. This avoids holding a single long-lived Graph client for all tenants.
/// </summary>
internal sealed class FactoryAuditScanService : IAuditScanService
{
    private readonly IGraphClientFactory _clientFactory;
    private readonly IAuditStore _store;
    private readonly ILogger<TenantCrawler> _crawlerLogger;
    private readonly ILogger<AuditScanService> _scanLogger;

    public FactoryAuditScanService(
        IGraphClientFactory clientFactory,
        IAuditStore store,
        ILogger<TenantCrawler> crawlerLogger,
        ILogger<AuditScanService> scanLogger)
    {
        _clientFactory = clientFactory;
        _store = store;
        _crawlerLogger = crawlerLogger;
        _scanLogger = scanLogger;
    }

    public async Task<Guid> RunScanAsync(
        LINKK.Domain.TenantConnection connection,
        AuditScanScope scope,
        IProgress<CrawlProgress>? progress,
        CancellationToken ct)
    {
        var graphClient = await _clientFactory.CreateAsync(connection, ct).ConfigureAwait(false);
        var sitesGateway = new GraphSitesGateway(graphClient);
        var groupsGateway = new GraphGroupsGateway(graphClient);
        var crawler = new TenantCrawler(sitesGateway, groupsGateway, _crawlerLogger);
        var service = new AuditScanService(crawler, _store, _scanLogger);
        return await service.RunScanAsync(connection, scope, progress, ct).ConfigureAwait(false);
    }
}
