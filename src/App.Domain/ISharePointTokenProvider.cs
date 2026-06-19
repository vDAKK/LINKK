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
    /// Acquire a bearer token for the given SharePoint host. In broker mode
    /// this is an app-only token minted by the broker for <paramref name="tenantId"/>;
    /// the tenant id selects the authority (app-only is per-tenant).
    /// </summary>
    /// <param name="spHost">Bare SP host — scheme + host, no path.</param>
    /// <param name="tenantId">Client tenant the token is minted for.</param>
    Task<string> GetSharePointTokenAsync(string spHost, Guid tenantId, CancellationToken cancellationToken);
}
