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
    /// Default delegated public-client app registration: the "Azure PowerShell"
    /// first-party clientId. Ships with a broad first-party consent set so the
    /// operator hits fewer "admin consent required" prompts. Kept in sync with
    /// ConnectionViewModel.DefaultClientId / PowerPlatformAuth.DefaultClientId.
    /// </summary>
    public const string AppClientId = "1950a258-227b-4e31-a9cf-717495945fc2";

    private readonly string _clientId;
    private readonly ILogger<DelegatedSharePointTokenProvider> _logger;
    private readonly ConcurrentDictionary<Guid, IPublicClientApplication> _apps = new();

    public DelegatedSharePointTokenProvider(string clientId, ILogger<DelegatedSharePointTokenProvider> logger)
    {
        _clientId = clientId;
        _logger = logger;
    }

    public Task<string> GetSharePointTokenAsync(string spHost, Guid tenantId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(spHost))
            throw new ArgumentException("spHost required", nameof(spHost));

        var app = _apps.GetOrAdd(tenantId, BuildApp);
        var scope = spHost.TrimEnd('/') + "/.default";
        return AcquireAsync(app, new[] { scope }, cancellationToken);
    }

    private IPublicClientApplication BuildApp(Guid tenantId)
    {
        // Empty tenant id → "organizations" lets the user sign in to whatever
        // tenant their account belongs to (works for any single tenant); a
        // concrete id pins the authority so cross-tenant source+target stay
        // independent.
        var authorityTenant = tenantId == Guid.Empty ? "organizations" : tenantId.ToString("D");
        _logger.LogInformation(
            "Building delegated SP MSAL client for tenant {Tenant} (clientId {ClientId}).",
            authorityTenant, _clientId);
        return PublicClientApplicationBuilder
            .Create(_clientId)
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
