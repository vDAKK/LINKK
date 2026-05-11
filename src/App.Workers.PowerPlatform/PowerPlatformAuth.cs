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
    /// <summary>Microsoft Azure PowerShell first-party client id.</summary>
    private const string ClientId = "1950a258-227b-4e31-a9cf-717495945fc2";

    /// <summary>BAP API resource — environments list, governance, …</summary>
    private const string BapResource = "https://api.bap.microsoft.com/";

    /// <summary>Power Apps service resource — connections list, custom connectors, …</summary>
    private const string PowerAppsResource = "https://service.powerapps.com/";

    /// <summary>Microsoft Graph — SP sites/lists browsing.</summary>
    private const string GraphResource = "https://graph.microsoft.com/";

    private readonly IPublicClientApplication _app;
    private readonly ILogger<PowerPlatformAuth> _logger;

    public PowerPlatformAuth(ILogger<PowerPlatformAuth> logger)
    {
        _logger = logger;
        _app = PublicClientApplicationBuilder
            .Create(ClientId)
            .WithAuthority("https://login.microsoftonline.com/organizations")
            .WithRedirectUri("http://localhost")
            .Build();
    }

    public Task<string> GetBapTokenAsync(CancellationToken cancellationToken) =>
        AcquireTokenAsync(new[] { BapResource + ".default" }, cancellationToken);

    public Task<string> GetPowerAppsTokenAsync(CancellationToken cancellationToken) =>
        AcquireTokenAsync(new[] { PowerAppsResource + ".default" }, cancellationToken);

    public Task<string> GetGraphTokenAsync(CancellationToken cancellationToken) =>
        AcquireTokenAsync(new[] { GraphResource + ".default" }, cancellationToken);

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
