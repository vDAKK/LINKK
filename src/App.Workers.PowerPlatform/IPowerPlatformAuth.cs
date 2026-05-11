namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Acquires delegated bearer tokens for Power Platform endpoints. Two
/// distinct token resources are involved on every flow:
///   - BAP API (<c>https://api.bap.microsoft.com</c>) for environment list
///   - Dataverse Web API (<c>https://&lt;org&gt;.crm.dynamics.com</c>) for solutions/exports
/// The implementation is expected to share a single MSAL token cache so the
/// user signs in once and both resources resolve silently afterwards.
/// </summary>
public interface IPowerPlatformAuth
{
    /// <summary>
    /// Bearer token for the BAP control-plane (envs, recommendations, …).
    /// First call triggers the interactive sign-in popup; subsequent calls
    /// hit the in-memory MSAL token cache.
    /// </summary>
    Task<string> GetBapTokenAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Bearer token for a specific Dataverse environment. The scope is the
    /// environment URL itself ("<paramref name="environmentUrl"/>/.default")
    /// — Dataverse is a per-tenant-per-env resource, not a single global one.
    /// </summary>
    Task<string> GetDataverseTokenAsync(string environmentUrl, CancellationToken cancellationToken);

    /// <summary>
    /// Bearer token for the Power Apps service (<c>service.powerapps.com</c>)
    /// — used to list connections per environment + connector, the API
    /// surface needed to populate the connection-reference rebinding
    /// dropdowns at import time.
    /// </summary>
    Task<string> GetPowerAppsTokenAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Bearer token for Microsoft Graph (<c>graph.microsoft.com</c>). Used
    /// to browse SharePoint sites + their lists when the user types a
    /// target SP URL — gives us a tenant-agnostic, cross-site picker
    /// without forcing the user through a separate SP auth flow.
    /// </summary>
    Task<string> GetGraphTokenAsync(CancellationToken cancellationToken);
}
