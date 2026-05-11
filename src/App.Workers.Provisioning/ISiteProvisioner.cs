using LINKK.Domain;

namespace LINKK.Workers.Provisioning;

/// <summary>
/// Provisions a brand-new SharePoint modern site on a target tenant.
/// Used by the Connection tab's "Créer un nouveau site" flow so a user
/// can clone a source site into a target tenant where the destination
/// site doesn't exist yet (= the typical "site copy from zero" scenario).
/// Implementation uses SharePoint's SPSiteManager/Create REST endpoint
/// which works for Communication + modern Team sites and only requires
/// the user's delegated permissions (no admin endpoint).
/// </summary>
public interface ISiteProvisioner
{
    /// <summary>
    /// Create a modern site on the tenant identified by <paramref name="request"/>.
    /// Returns the absolute URL of the new site once SharePoint reports it
    /// as fully provisioned. Throws on validation / permission errors;
    /// the caller surfaces the error message to the UI.
    /// </summary>
    Task<Uri> CreateModernSiteAsync(SiteCreationRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Inputs for a single site creation. <see cref="AdminContextConnection"/>
/// is reused only for auth — its SiteUrl can point at any existing site on
/// the same tenant; the MSAL token works tenant-wide. <see cref="NewSiteUrl"/>
/// is where the new site lands; <see cref="DisplayName"/> is the human
/// title. <see cref="Template"/> picks between Communication / Team-no-group.
/// </summary>
public sealed record SiteCreationRequest(
    TenantConnection AdminContextConnection,
    Uri NewSiteUrl,
    string DisplayName,
    SiteTemplate Template,
    int LanguageLcid = 1036,
    string? OwnerLogin = null);

/// <summary>
/// Supported templates. We deliberately omit "GROUP" (M365 group-connected
/// team site) for the POC — it requires Microsoft 365 group provisioning,
/// owner/member assignment, and runs through a different REST surface.
/// Add it later if users ask.
/// </summary>
public enum SiteTemplate
{
    /// <summary>Communication site — <c>SITEPAGEPUBLISHING#0</c>.</summary>
    Communication,
    /// <summary>Modern Team site (no M365 group) — <c>STS#3</c>.</summary>
    TeamWithoutGroup,
}
