using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Identity;

public sealed class SharePointPrincipalEnsurer : ISharePointPrincipalEnsurer
{
    private readonly IPnPContextProvider _contexts;
    private readonly ILogger<SharePointPrincipalEnsurer> _logger;

    public SharePointPrincipalEnsurer(IPnPContextProvider contexts, ILogger<SharePointPrincipalEnsurer> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<string?> EnsureAsync(TenantConnection target, string loginOrUpn, CancellationToken ct)
    {
        try
        {
            var ctx = await _contexts.GetOrCreateAsync(target, ct).ConfigureAwait(false);
            var user = await ctx.Web.EnsureUserAsync(loginOrUpn).ConfigureAwait(false);
            return user.LoginName;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "EnsureUser failed for {Login} on {Tenant}", loginOrUpn, target.TenantDomain);
            return null;
        }
    }
}
