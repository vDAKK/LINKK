namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// One Power Apps customized SharePoint list form discovered on the source
/// tenant. <see cref="ListId"/> is the SharePoint list GUID the form is
/// bound to; <see cref="AppId"/> is the Power Apps canvas app GUID that
/// the migration tool needs in order to export/rebind/republish it.
/// <see cref="EnvironmentId"/> is the Power Platform environment that owns
/// the form-app — usually the "Default" env of the source tenant, but a
/// tenant can have several so we never assume.
/// </summary>
public sealed record CustomFormBinding(
    Guid ListId,
    string AppId,
    string AppName,
    string DisplayName,
    string SiteUrl,
    Guid? SiteId,
    string EnvironmentId,
    /// <summary>
    /// The exact RootFolder property-bag key SharePoint used on the SOURCE list
    /// to bind this form, and its raw value.
    ///
    /// Both are carried so the migrator can re-bind the target list by MIRRORING
    /// what the source actually had, instead of guessing a key name and a value
    /// format. Microsoft has used several key names over the years and the value
    /// is sometimes a bare GUID, sometimes a URL or JSON wrapper around one —
    /// replaying the source's own shape with the app id substituted is the only
    /// form of this write that isn't a guess.
    ///
    /// Null when the binding came from the Power Platform side (app enumeration)
    /// rather than from a property-bag read, in which case re-binding is not
    /// attempted.
    /// </summary>
    string? MarkerKey = null,
    string? MarkerRawValue = null);

/// <summary>
/// Discovery surface that maps SharePoint lists to their Power Apps
/// customized forms. Two-step strategy:
///   1. Enumerate canvas apps in a Power Platform environment with
///      <c>appType=FormApp</c> — these are the Power Apps customized
///      forms (the SharePoint UI calls them "Customize forms"; the API
///      surfaces them as a distinct appType).
///   2. For each FormApp, parse the SharePoint connection-reference
///      hidden in <c>properties.connectionReferences</c> to extract the
///      bound (siteUrl, listId) pair.
/// Detection is environment-scoped because a tenant can hold dozens of
/// envs and each can host form-apps for the same SP site — we surface
/// every binding rather than guessing which env "owns" a list.
/// </summary>
public interface ICustomFormDetector
{
    /// <summary>
    /// Scans the given environment and returns every FormApp that binds
    /// to a list on <paramref name="spSiteUrl"/>. The map keys are list
    /// GUIDs; the values are everything the migration pipeline needs to
    /// export + republish.
    /// </summary>
    /// <param name="environment">Power Platform environment to scan
    /// (typically the source tenant's default env, but the caller can
    /// also scan a specific dev/uat env).</param>
    /// <param name="spSiteUrl">SharePoint site URL the lists live on, e.g.
    /// <c>https://contoso.sharepoint.com/sites/marketing</c>. Used to
    /// filter FormApps to those bound to this site only — other sites'
    /// forms are excluded.</param>
    Task<IReadOnlyDictionary<Guid, CustomFormBinding>> ScanAsync(
        PowerPlatformEnvironment environment,
        string spSiteUrl,
        CancellationToken cancellationToken);

    /// <summary>
    /// Convenience helper that scans every environment available to the
    /// signed-in user and merges the results. Useful for the integrated
    /// migration view where we don't ask the user which env to scan —
    /// any env they can see that hosts forms bound to the source site
    /// gets picked up. Bindings are deduped by <see cref="CustomFormBinding.ListId"/>
    /// (one list × one form-app at most, by SharePoint design).
    /// </summary>
    Task<IReadOnlyDictionary<Guid, CustomFormBinding>> ScanAllEnvironmentsAsync(
        string spSiteUrl,
        CancellationToken cancellationToken);

    /// <summary>
    /// SP-side detection for a single list. Reads the list's RootFolder
    /// property bag via SP REST and looks for the Power Apps form-app
    /// markers SharePoint writes when a user customizes a list form
    /// via Power Apps (<c>vti_x005f_listformwebpartappid</c> and friends).
    /// Returns null when no marker is found.
    ///
    /// This is more reliable than the Power Apps API scan because:
    ///   - SharePoint is the source of truth for "is this list's form
    ///     customized" — Power Apps tracks the app, not the binding.
    ///   - The basic <c>/apps</c> Power Apps endpoint strips the
    ///     <c>dataSources</c> sub-tree from connection references, so
    ///     we can't tell which list an app is bound to without
    ///     fetching each app individually (slow + needs PowerApps
    ///     token, triggering an extra MSAL popup).
    ///   - One REST call per list, on the same SP context the rest of
    ///     the app already uses (no extra auth surface).
    /// </summary>
    Task<CustomFormBinding?> DetectFormForListAsync(
        LINKK.Domain.TenantConnection connection,
        Guid listId,
        CancellationToken cancellationToken);
}
