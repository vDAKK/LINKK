using Microsoft.Extensions.Logging;
using LINKK.Domain;

namespace LINKK.Workers.Identity;

/// <summary>
/// Phase 0 stub. Real implementation (Phase 2) uses Microsoft.Graph to resolve
/// users and groups by UPN, mail, or object id, populating the Mapping table.
/// </summary>
public interface IIdentityResolver
{
    Task<string?> ResolveUserAsync(TenantConnection target, string sourceUpnOrEmail, CancellationToken cancellationToken);

    Task<string?> ResolveGroupAsync(TenantConnection target, string sourceGroupName, CancellationToken cancellationToken);
}

public sealed class IdentityResolver : IIdentityResolver
{
    private readonly ILogger<IdentityResolver> _logger;

    public IdentityResolver(ILogger<IdentityResolver> logger)
    {
        _logger = logger;
    }

    public Task<string?> ResolveUserAsync(TenantConnection target, string sourceUpnOrEmail, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stub: would resolve user {Upn} on tenant {TenantId}", sourceUpnOrEmail, target.TenantId);
        return Task.FromResult<string?>(null);
    }

    public Task<string?> ResolveGroupAsync(TenantConnection target, string sourceGroupName, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stub: would resolve group {Name} on tenant {TenantId}", sourceGroupName, target.TenantId);
        return Task.FromResult<string?>(null);
    }
}
