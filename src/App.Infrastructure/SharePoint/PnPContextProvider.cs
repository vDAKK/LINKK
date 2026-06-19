using System.Collections.Concurrent;
using LINKK.Domain;
using Microsoft.Extensions.Logging;
using PnP.Core.Services;

namespace LINKK.Infrastructure.SharePoint;

/// <summary>
/// Caches a PnPContext per source/target connection. Auth is delegated to
/// <see cref="ISharePointTokenProvider"/> via <see cref="SharedMsalAuthProvider"/>
/// (broker mode — no interactive fallback).
/// </summary>
public sealed class PnPContextProvider : IPnPContextProvider, IAsyncDisposable
{
    /// <summary>
    /// Azure PowerShell first-party client id (multi-tenant, broadly
    /// pre-consented for SharePoint + Dataverse + BAP delegated scopes).
    /// Replaces the PnP Management Shell appId (31359c7f-…) which was
    /// also pre-consented on most tenants but occasionally required
    /// per-tenant admin consent — Azure PowerShell ships with a wider
    /// pre-consent set so users hit a single MSAL popup instead of the
    /// "admin consent required" wall. Same clientId LINKK's Power
    /// Platform path uses, so future iterations can share an MSAL token
    /// cache across SP + PP without re-prompting.
    /// </summary>
    public static readonly Guid DefaultClientId = Guid.Parse("1950a258-227b-4e31-a9cf-717495945fc2");

    private readonly IPnPContextFactory _factory;
    private readonly ISharePointTokenProvider? _sharedTokens;
    private readonly ILogger<PnPContextProvider> _logger;
    private readonly ConcurrentDictionary<Uri, PnPContext> _contexts = new();

    /// <summary>
    /// Auth providers cached SEPARATELY from the PnPContexts. ResetAsync drops
    /// the context (to recover from PnP.Core 1.15 internal-state poisoning)
    /// but KEEPS the auth provider so its in-memory MSAL token cache survives
    /// — otherwise every reset triggers an interactive sign-in popup, which
    /// is exactly the regression the user was seeing.
    /// </summary>
    private readonly ConcurrentDictionary<Uri, IAuthenticationProvider> _authProviders = new();

    public PnPContextProvider(
        IPnPContextFactory factory,
        ISharePointTokenProvider? sharedTokens,
        ILogger<PnPContextProvider> logger)
    {
        _factory = factory;
        // Routes PnP.Core auth through the shared token provider
        // (= same MSAL client as PowerPlatformAuth = one popup for SP +
        // Power Platform combined). Must be non-null — broker mode requires it.
        _sharedTokens = sharedTokens;
        _logger = logger;
    }

    public async Task<PnPContext> GetOrCreateAsync(TenantConnection connection, CancellationToken cancellationToken)
    {
        if (_contexts.TryGetValue(connection.SiteUrl, out var existing))
        {
            return existing;
        }

        // Reuse the cached auth provider when possible so its MSAL token
        // cache (in-process) survives across context resets.
        var authProvider = _authProviders.GetOrAdd(connection.SiteUrl, _ =>
        {
            if (_sharedTokens is null)
                throw new InvalidOperationException(
                    "Broker mode requires an ISharePointTokenProvider (BrokerSharePointTokenProvider). " +
                    "No interactive fallback is available.");

            _logger.LogInformation(
                "Using broker SP token provider for {SiteUrl} (tenant {TenantId}).",
                connection.SiteUrl, connection.TenantId);
            return new SharedMsalAuthProvider(_sharedTokens, connection.TenantId);
        });

        _logger.LogInformation("Creating PnP context for {SiteUrl}", connection.SiteUrl);
        var context = await _factory.CreateAsync(connection.SiteUrl, authProvider).ConfigureAwait(false);
        _contexts[connection.SiteUrl] = context;
        return context;
    }

    public Task ResetAsync(TenantConnection connection)
    {
        if (_contexts.TryRemove(connection.SiteUrl, out var oldCtx))
        {
            try { oldCtx.Dispose(); } catch { /* best-effort, the context may
                already be in a partial state — disposing is just cleanup. */ }
            _logger.LogInformation("Reset PnP context for {SiteUrl} (auth provider kept; token cache survives).", connection.SiteUrl);
        }
        // Important: do NOT remove from _authProviders — the MSAL token cache
        // lives on the auth provider instance and we want to reuse it after
        // the next GetOrCreateAsync to avoid a re-sign-in popup.
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(TenantConnection connection)
    {
        if (_contexts.TryRemove(connection.SiteUrl, out var ctx))
        {
            ctx.Dispose();
            _logger.LogInformation("Disconnected from {SiteUrl}", connection.SiteUrl);
        }
        // Disconnect (vs Reset) drops the auth provider too — full logout.
        _authProviders.TryRemove(connection.SiteUrl, out _);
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
