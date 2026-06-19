using LINKK.Desktop.ViewModels;
using LINKK.Desktop.Views;
using LINKK.Infrastructure;
using LINKK.Workers.Discovery;
using LINKK.Workers.Discovery.Assessment;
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

        // Broker auth spine (Task 6 infra). BrokerBaseUrl: TODO move to appsettings.
        const string BrokerBaseUrl = "https://localhost:5001/"; // TODO: move to appsettings
        builder.Services.AddLinkkBroker(new Uri(BrokerBaseUrl));
        builder.Services.AddSingleton<LINKK.Infrastructure.Broker.IBrowserLauncher, LINKK.Desktop.Services.ProcessBrowserLauncher>();
        builder.Services.AddSingleton<LINKK.Infrastructure.Broker.TenantAuthorizationService>();

        // ListCopyService falls back to direct REST POST against
        // AddValidateUpdateItemUsingPath when PnP.Core's dictionary-add
        // serialiser trips on the AutoIndexed-not-loaded bug. The fallback
        // uses IHttpClientFactory rather than holding its own HttpClient
        // so the runtime pools sockets correctly.
        builder.Services.AddHttpClient();

        // Worker services
        builder.Services.AddSingleton<IDiscoveryService, DiscoveryService>();
        builder.Services.AddSingleton<IAssessmentService, AssessmentService>();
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
        // PowerPlatformAuth is registered as BOTH IPowerPlatformAuth AND
        // ISharePointTokenProvider — the same instance — so the PnPContextProvider
        // can route SharePoint REST tokens through the same MSAL client.
        // Net result: one popup for SP + BAP + PowerApps + Graph instead
        // of one per resource family. (User app reg must have all those
        // delegated permissions; see ConnectionViewModel's auto-push.)
        builder.Services.AddSingleton<PowerPlatformAuth>();
        builder.Services.AddSingleton<IPowerPlatformAuth>(sp => sp.GetRequiredService<PowerPlatformAuth>());
        builder.Services.AddSingleton<LINKK.Domain.ISharePointTokenProvider>(sp => sp.GetRequiredService<PowerPlatformAuth>());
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
