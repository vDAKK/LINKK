namespace LINKK.Domain;

/// <summary>
/// Token-acquisition contract for SharePoint REST calls. Implemented by
/// the Power Platform auth singleton (which already holds an MSAL public-
/// client for BAP / PowerApps / Graph) so a SECOND MSAL client isn't
/// needed for SharePoint REST. Result: one MSAL instance, one
/// token cache, one popup serving every Microsoft surface — instead
/// of the previous one-popup-per-resource-family experience.
///
/// Domain layer because both <c>App.Workers.PowerPlatform</c> (provides
/// the implementation) and <c>App.Infrastructure</c> (consumes via the
/// custom PnP.Core IAuthenticationProvider) need to reference it,
/// without creating a circular project dependency.
/// </summary>
public interface ISharePointTokenProvider
{
    /// <summary>
    /// Acquire a delegated bearer token for the given SharePoint host
    /// (e.g. <c>https://contoso.sharepoint.com</c>). First call may
    /// trigger an interactive MSAL popup; subsequent calls hit the
    /// shared in-memory cache.
    /// </summary>
    /// <param name="spHost">Bare SP host — scheme + host, no path.</param>
    Task<string> GetSharePointTokenAsync(string spHost, CancellationToken cancellationToken);
}
