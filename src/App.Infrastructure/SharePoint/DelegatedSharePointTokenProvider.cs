using System.Collections.Concurrent;
using LINKK.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;

namespace LINKK.Infrastructure.SharePoint;

/// <summary>
/// Delegated, interactive SharePoint token provider — the "ShareGate-without-
/// the-broker" path. Uses ONE multi-tenant app registration (a public client,
/// no secret, no certificate) that the operator created once. On any tenant
/// where the operator has a service/admin account, the first sign-in shows the
/// Microsoft consent screen; after that, tokens come from the in-process MSAL
/// cache silently.
///
/// Why one MSAL client PER TENANT: cross-tenant migration needs tokens for the
/// source tenant AND the target tenant at the same time. A single MSAL public
/// client is pinned to one authority, so we keep one client per tenant id,
/// each built with authority <c>https://login.microsoftonline.com/{tenantId}</c>.
/// When the tenant id is unknown (<see cref="Guid.Empty"/>) we fall back to the
/// <c>organizations</c> authority and let the interactive sign-in resolve the
/// tenant from the chosen account.
/// </summary>
public sealed class DelegatedSharePointTokenProvider : ISharePointTokenProvider
{
    /// <summary>
    /// Fallback delegated public-client app registration, used only when a
    /// connection doesn't carry its own <c>AppClientId</c>. LINKK's own
    /// multi-tenant Entra app, consented for SharePoint + Graph delegated
    /// scopes. Kept in sync with ConnectionViewModel.DefaultClientId /
    /// PowerPlatformAuth.DefaultClientId.
    /// </summary>
    public const string AppClientId = "40aa2512-d55d-41ec-87da-c3634d81f19c";

    /// <summary>
    /// Specific SharePoint DELEGATED permission scopes requested at sign-in.
    /// We deliberately do NOT use "{spHost}/.default": ".default" forces
    /// consent to EVERY permission the app registration declares — including
    /// the Power Platform (BAP / PowerApps / Environment Service) delegated
    /// permissions bundled into the same unified app reg. On a tenant where
    /// Power Platform isn't provisioned (no Environment-Service service
    /// principal) that whole-app consent fails with AADSTS650052 and blocks
    /// even a SharePoint-only sign-in. Requesting resource-specific scopes
    /// triggers INCREMENTAL consent limited to SharePoint, so an operator who
    /// only does SharePoint migration can connect without Power Platform.
    ///
    /// These are the SharePoint delegated permissions the unified app reg
    /// declares (full-control of sites for list/item/page/permission copy, and
    /// user-directory read for identity resolution / EnsureUser). If the app
    /// reg is re-provisioned with a different SharePoint permission set, adjust
    /// this list — an undeclared scope surfaces as AADSTS65005/70011 at sign-in.
    /// </summary>
    private static readonly string[] SharePointDelegatedScopes =
    {
        "AllSites.FullControl",
        "User.Read.All",
    };

    private readonly string _defaultClientId;
    private readonly ILogger<DelegatedSharePointTokenProvider> _logger;

    // One MSAL public client per (clientId, tenant). The clientId is part of
    // the key because the operator can connect source and target with DIFFERENT
    // app registrations, and the app reg drives which delegated SharePoint
    // permissions the minted token carries — keying on tenant alone would reuse
    // the wrong app reg's client and SharePoint would reject the token (401).
    private readonly ConcurrentDictionary<(string ClientId, Guid TenantId), IPublicClientApplication> _apps = new();

    public DelegatedSharePointTokenProvider(string clientId, ILogger<DelegatedSharePointTokenProvider> logger)
    {
        _defaultClientId = clientId;
        _logger = logger;
    }

    public Task<string> GetSharePointTokenAsync(string spHost, Guid tenantId, Guid appClientId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(spHost))
            throw new ArgumentException("spHost required", nameof(spHost));

        // Honour the connection's app registration. The operator registers ONE
        // multi-tenant app with SharePoint delegated permissions and consents it
        // per tenant; that app reg id arrives here as appClientId. Falling back
        // to the built-in default only when the connection didn't specify one.
        var clientId = appClientId == Guid.Empty ? _defaultClientId : appClientId.ToString("D");
        var app = _apps.GetOrAdd((clientId, tenantId), key => BuildApp(key.ClientId, key.TenantId));
        // Resource-qualified, SharePoint-only scopes (see SharePointDelegatedScopes)
        // — NOT "{host}/.default" — so consent stays limited to SharePoint and a
        // Power-Platform-less tenant doesn't fail the sign-in with AADSTS650052.
        var host = spHost.TrimEnd('/');
        var scopes = Array.ConvertAll(SharePointDelegatedScopes, s => $"{host}/{s}");
        return AcquireAsync(app, scopes, cancellationToken);
    }

    private IPublicClientApplication BuildApp(string clientId, Guid tenantId)
    {
        // Empty tenant id → "organizations" lets the user sign in to whatever
        // tenant their account belongs to (works for any single tenant); a
        // concrete id pins the authority so cross-tenant source+target stay
        // independent.
        var authorityTenant = tenantId == Guid.Empty ? "organizations" : tenantId.ToString("D");
        _logger.LogInformation(
            "Building delegated SP MSAL client for tenant {Tenant} (clientId {ClientId}).",
            authorityTenant, clientId);
        return PublicClientApplicationBuilder
            .Create(clientId)
            .WithAuthority($"https://login.microsoftonline.com/{authorityTenant}")
            .WithRedirectUri("http://localhost")
            .Build();
    }

    private async Task<string> AcquireAsync(
        IPublicClientApplication app, string[] scopes, CancellationToken cancellationToken)
    {
        // Silent first — pulls from the in-process cache when this tenant was
        // already signed in. Falls through to interactive on the first call.
        var accounts = await app.GetAccountsAsync().ConfigureAwait(false);
        var account = accounts.FirstOrDefault();
        try
        {
            if (account is not null)
            {
                var silent = await app.AcquireTokenSilent(scopes, account)
                    .ExecuteAsync(cancellationToken).ConfigureAwait(false);
                return silent.AccessToken;
            }
        }
        catch (MsalUiRequiredException)
        {
            // Token expired or scope not cached — fall through to interactive.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Silent SP token acquisition failed; falling back to interactive.");
        }

        var interactive = await app.AcquireTokenInteractive(scopes)
            .WithUseEmbeddedWebView(false)
            .ExecuteAsync(cancellationToken).ConfigureAwait(false);
        return interactive.AccessToken;
    }
}
