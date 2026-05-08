using LINKK.Application.Jobs;
using LINKK.Application.Throttling;
using LINKK.Infrastructure.Auth;
using LINKK.Infrastructure.Persistence;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.DependencyInjection;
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
}
