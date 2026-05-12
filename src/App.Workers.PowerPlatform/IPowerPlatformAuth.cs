using LINKK.Domain;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Acquires delegated bearer tokens for Power Platform endpoints. Two
/// distinct token resources are involved on every flow:
///   - BAP API (<c>https://api.bap.microsoft.com</c>) for environment list
///   - Dataverse Web API (<c>https://&lt;org&gt;.crm.dynamics.com</c>) for solutions/exports
/// The implementation is expected to share a single MSAL token cache so the
/// user signs in once and both resources resolve silently afterwards.
///
/// Also implements <see cref="ISharePointTokenProvider"/> so a custom PnP.Core
/// auth provider can route SharePoint REST tokens through the SAME MSAL
/// client — one instance, one cache, one popup for every Microsoft surface.
/// </summary>
public interface IPowerPlatformAuth : ISharePointTokenProvider
{
    /// <summary>
    /// Switch the underlying MSAL client to a specific app registration +
    /// tenant. Called by the Connexions tab whenever the user (re-)connects
    /// — that pushes the user's working app reg into the Power Platform
    /// auth path so BAP / PowerApps / Graph / Dataverse all flow through
    /// the SAME app reg the SharePoint REST path uses (= one MSAL popup,
    /// one app reg to consent, instead of one per scope family).
    /// Passing <see cref="Guid.Empty"/> for either arg keeps the existing
    /// value. Passing both as Empty resets to the Azure PowerShell
    /// first-party default.
    /// </summary>
    void Configure(Guid appClientId, Guid tenantId);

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

    // GetSharePointTokenAsync inherited from ISharePointTokenProvider.
}
