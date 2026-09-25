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
        builder.Services.AddSingleton<LINKK.Domain.ISharePointTokenProvider>(sp =>
            new LINKK.Infrastructure.SharePoint.DelegatedSharePointTokenProvider(
                LINKK.Infrastructure.SharePoint.DelegatedSharePointTokenProvider.AppClientId,
                sp.GetRequiredService<ILogger<LINKK.Infrastructure.SharePoint.DelegatedSharePointTokenProvider>>()));

        // Governance: audit store + per-scan service factory.
        // IAuditScanService is not a singleton because it needs a TenantConnection
        // at call time. Instead it is built transiently via a factory delegate that
        // resolves gateways from a per-scan GraphServiceClient.
        builder.Services.AddSingleton<IAuditStore, AuditStore>();
        builder.Services.AddSingleton<LINKK.Workers.Governance.Inventory.IInventoryReadService,
            LINKK.Workers.Governance.Inventory.InventoryReadService>();
        builder.Services.AddTransient<IAuditScanService>(sp =>
            new FactoryAuditScanService(
                sp.GetRequiredService<IGraphClientFactory>(),
                sp.GetRequiredService<IAuditStore>(),
                sp.GetRequiredService<ILogger<TenantCrawler>>(),
                sp.GetRequiredService<ILogger<AuditScanService>>(),
                sp.GetRequiredService<ILogger<LINKK.Workers.Governance.Crawl.GraphGroupsGateway>>()));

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
        builder.Services.AddSingleton<IRoleDefinitionGateway, RoleDefinitionGateway>();
        builder.Services.AddSingleton<IRoleDefinitionMigrator, RoleDefinitionMigrator>();
        builder.Services.AddSingleton<ISharePointPrincipalEnsurer, SharePointPrincipalEnsurer>();
        builder.Services.AddSingleton<IIdentityResolver, IdentityResolver>();
        builder.Services.AddSingleton<IPermissionsCopyService, PermissionsCopyService>();
        // Read-only permissions matrix: shares the copy path's PnP query shapes
        // but needs no target tenant and never writes.
        builder.Services.AddSingleton<LINKK.Workers.Permissions.Matrix.IPermissionsMatrixService,
            LINKK.Workers.Permissions.Matrix.PermissionsMatrixService>();
        // The only service in the app that writes a SharePoint ACL. Everything
        // it does is planned and confirmed first; see PermissionChangePlanner.
        builder.Services.AddSingleton<LINKK.Workers.Permissions.Matrix.IPermissionsEditService,
            LINKK.Workers.Permissions.Matrix.PermissionsEditService>();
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
        // Gouvernance: tenant-scan screen (sites + groups snapshot).
        builder.Services.AddSingleton<GovernanceViewModel>();
        builder.Services.AddSingleton<PermissionsMatrixViewModel>();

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

