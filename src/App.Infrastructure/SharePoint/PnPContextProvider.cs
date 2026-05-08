using System.Collections.Concurrent;
using LINKK.Domain;
using Microsoft.Extensions.Logging;
using PnP.Core.Auth;
using PnP.Core.Services;

namespace LINKK.Infrastructure.SharePoint;

/// <summary>
/// Phase 1 implementation: caches a PnPContext per source/target connection.
/// Uses PnP.Core's InteractiveAuthenticationProvider — first call opens a browser
/// for delegated sign-in; subsequent calls reuse the cached MSAL token.
/// </summary>
public sealed class PnPContextProvider : IPnPContextProvider, IAsyncDisposable
{
    /// <summary>PnP Management Shell well-known client id (delegated, multi-tenant, pre-consented in many tenants).</summary>
    public static readonly Guid DefaultClientId = Guid.Parse("31359c7f-bd7e-475c-86db-fdb8c937548e");

    private readonly IPnPContextFactory _factory;
    private readonly ILogger<PnPContextProvider> _logger;
    private readonly ConcurrentDictionary<Uri, PnPContext> _contexts = new();

    public PnPContextProvider(IPnPContextFactory factory, ILogger<PnPContextProvider> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    public async Task<PnPContext> GetOrCreateAsync(TenantConnection connection, CancellationToken cancellationToken)
    {
        if (_contexts.TryGetValue(connection.SiteUrl, out var existing))
        {
            return existing;
        }

        var clientId = connection.AppClientId == Guid.Empty ? DefaultClientId : connection.AppClientId;
        var tenantId = connection.TenantId == Guid.Empty ? "common" : connection.TenantId.ToString("D");

        _logger.LogInformation("Creating PnP context for {SiteUrl} (clientId={ClientId} tenantId={TenantId})",
            connection.SiteUrl, clientId, tenantId);

        var authProvider = new InteractiveAuthenticationProvider(
            clientId.ToString("D"),
            tenantId,
            new Uri("http://localhost"));

        var context = await _factory.CreateAsync(connection.SiteUrl, authProvider).ConfigureAwait(false);
        _contexts[connection.SiteUrl] = context;
        return context;
    }

    public Task DisconnectAsync(TenantConnection connection)
    {
        if (_contexts.TryRemove(connection.SiteUrl, out var ctx))
        {
            ctx.Dispose();
            _logger.LogInformation("Disconnected from {SiteUrl}", connection.SiteUrl);
        }
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var ctx in _contexts.Values)
        {
            try
            {
                ctx.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to dispose PnP context");
            }
        }
        _contexts.Clear();
        await Task.CompletedTask.ConfigureAwait(false);
    }
}
