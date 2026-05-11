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
        builder.Services.AddSingleton<IPowerPlatformAuth, PowerPlatformAuth>();
        builder.Services.AddSingleton<IPowerPlatformDiscoveryService, PowerPlatformDiscoveryService>();

        // ViewModels
        builder.Services.AddSingleton<ShellViewModel>();
        builder.Services.AddSingleton<ConnectionViewModel>();
        builder.Services.AddSingleton<DiscoveryViewModel>();
        builder.Services.AddSingleton<AssessmentViewModel>();
        builder.Services.AddSingleton<MappingsViewModel>();
        builder.Services.AddSingleton<MigrationViewModel>();
        builder.Services.AddSingleton<JobHistoryViewModel>();
        builder.Services.AddSingleton<PowerPlatformViewModel>();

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
