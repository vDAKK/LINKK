using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// MSAL public-client implementation. Uses the well-known "Microsoft Azure
/// PowerShell" first-party clientId (<c>1950a258-227b-4e31-a9cf-717495945fc2</c>)
/// which is broadly pre-consented in tenants for control-plane APIs (BAP,
/// Dataverse, Graph). This means the user can sign in without us asking
/// them to register a custom Azure AD app first — same UX trick the PnP
/// path uses with the PnP Management Shell appId.
///
/// Token cache is in-process for the POC; long-term it should be persisted
/// alongside the SharePoint MSAL cache (DPAPI on Windows, Keychain on Mac)
/// so the user signs in once across sessions.
/// </summary>
public sealed class PowerPlatformAuth : IPowerPlatformAuth
{
    /// <summary>LINKK's own multi-tenant Entra app registration — the fixed
    /// app reg used across the whole tool (SharePoint + Graph + Dataverse + BAP
    /// delegated scopes). Configure() can still override it per session. Kept in
    /// sync with ConnectionViewModel.DefaultClientId /
    /// DelegatedSharePointTokenProvider.AppClientId. The previous Azure PowerShell
    /// first-party id (1950a258-…) lacked SharePoint delegated consent on customer
    /// tenants and returned 401 on REST calls.</summary>
    private const string DefaultClientId = "40aa2512-d55d-41ec-87da-c3634d81f19c";

    /// <summary>BAP API resource — environments list, governance, …</summary>
    private const string BapResource = "https://api.bap.microsoft.com/";

    /// <summary>Power Apps service resource — connections list, custom connectors, …</summary>
    private const string PowerAppsResource = "https://service.powerapps.com/";

    /// <summary>Microsoft Graph — SP sites/lists browsing.</summary>
    private const string GraphResource = "https://graph.microsoft.com/";

    private IPublicClientApplication _app;
    private string _activeClientId = DefaultClientId;
    private string _activeTenantId = "organizations";
    private readonly ILogger<PowerPlatformAuth> _logger;
    private readonly object _appLock = new();

    public PowerPlatformAuth(ILogger<PowerPlatformAuth> logger)
    {
        _logger = logger;
        _app = BuildApp(_activeClientId, _activeTenantId);
    }

    public void Configure(Guid appClientId, Guid tenantId)
    {
        var newCid = appClientId == Guid.Empty ? _activeClientId : appClientId.ToString("D");
        var newTid = tenantId == Guid.Empty ? _activeTenantId : tenantId.ToString("D");
        lock (_appLock)
        {
            if (string.Equals(newCid, _activeClientId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(newTid, _activeTenantId, StringComparison.OrdinalIgnoreCase))
            {
                return; // no-op: same config
            }
            _activeClientId = newCid;
            _activeTenantId = newTid;
            _app = BuildApp(newCid, newTid);
            _logger.LogInformation(
                "PowerPlatformAuth reconfigured: clientId={ClientId} tenantId={TenantId}. " +
                "Subsequent Power Platform tokens use this app registration.",
                newCid, newTid);
        }
    }

    private static IPublicClientApplication BuildApp(string clientId, string tenantId) =>
        PublicClientApplicationBuilder
            .Create(clientId)
            .WithAuthority($"https://login.microsoftonline.com/{tenantId}")
            .WithRedirectUri("http://localhost")
            .Build();

    public Task<string> GetBapTokenAsync(CancellationToken cancellationToken) =>
        AcquireTokenAsync(new[] { BapResource + ".default" }, cancellationToken);

    public Task<string> GetPowerAppsTokenAsync(CancellationToken cancellationToken) =>
        AcquireTokenAsync(new[] { PowerAppsResource + ".default" }, cancellationToken);

    public Task<string> GetGraphTokenAsync(CancellationToken cancellationToken) =>
        AcquireTokenAsync(new[] { GraphResource + ".default" }, cancellationToken);

    public Task<string> GetSharePointTokenAsync(string spHost, Guid tenantId, Guid appClientId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(spHost))
            throw new ArgumentException("spHost required", nameof(spHost));
        // Delegated PP path: the active clientId + authority are set globally via
        // Configure(), so both tenantId and appClientId are informational here.
        // Broker mode uses BrokerSharePointTokenProvider instead of this impl.
        var trimmed = spHost.TrimEnd('/');
        var resource = trimmed + "/.default";
        return AcquireTokenAsync(new[] { resource }, cancellationToken);
    }

    public Task<string> GetDataverseTokenAsync(string environmentUrl, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(environmentUrl))
            throw new ArgumentException("environmentUrl required", nameof(environmentUrl));
        var resource = environmentUrl.TrimEnd('/') + "/.default";
        return AcquireTokenAsync(new[] { resource }, cancellationToken);
    }

    private async Task<string> AcquireTokenAsync(IEnumerable<string> scopes, CancellationToken cancellationToken)
    {
        // Try silent first — pulls from MSAL's in-process cache when a previous
        // call already signed the user in. Falls through to interactive on the
        // first call (or when the account is gone, e.g., after user logout).
        var accounts = await _app.GetAccountsAsync().ConfigureAwait(false);
        var account = accounts.FirstOrDefault();
        try
        {
            if (account is not null)
            {
                var silent = await _app.AcquireTokenSilent(scopes, account)
                    .ExecuteAsync(cancellationToken).ConfigureAwait(false);
                return silent.AccessToken;
            }
        }
        catch (MsalUiRequiredException)
        {
            // Token expired or scope not in cache — fall through to interactive.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Silent token acquisition failed; falling back to interactive.");
        }

        var interactive = await _app.AcquireTokenInteractive(scopes)
            .WithUseEmbeddedWebView(false)
            .ExecuteAsync(cancellationToken).ConfigureAwait(false);
        return interactive.AccessToken;
    }
}
