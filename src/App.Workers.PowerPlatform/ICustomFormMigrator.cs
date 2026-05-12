using LINKK.Domain;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Outcome of one form-migration attempt. Pure DTO consumed by the
/// orchestrator + the migration report.
/// </summary>
public sealed record CustomFormMigrationResult(
    bool Succeeded,
    string Phase,
    string? Message,
    string? NewAppId)
{
    public static CustomFormMigrationResult Ok(string phase, string? newAppId = null, string? message = null) =>
        new(true, phase, message, newAppId);

    public static CustomFormMigrationResult Fail(string phase, string message) =>
        new(false, phase, message, null);

    public static CustomFormMigrationResult NotImplemented(string phase, string message) =>
        new(false, phase, message, null);
}

/// <summary>
/// Migrates a single Power Apps customized SharePoint list form between
/// tenants (or between sites on the same tenant) to follow an active
/// SharePoint list migration. Three actions are supported:
///
///   - <see cref="MigrateAsync"/> — full pipeline: export the source
///     form-app, rewrite its DataSource bindings (TenantId / SiteId /
///     ListId), republish on the target env, and re-link it to the
///     target list. This is the heavy lift; the .msapp rewrite step
///     uses Microsoft.PowerPlatform.Formulas.Tools.
///
///   - <see cref="StripAsync"/> — ensure the target list shows the
///     stock SharePoint form, regardless of what custom form the
///     source had. Idempotent and safe to run repeatedly.
///
/// Each method returns a <see cref="CustomFormMigrationResult"/> so the
/// caller can fold form-level outcomes into the multi-list report
/// without aborting the whole run on a single form failure.
/// </summary>
public interface ICustomFormMigrator
{
    /// <summary>
    /// Export-rewrite-publish-link pipeline. <paramref name="targetListId"/>
    /// is the GUID assigned by SharePoint when LINKK provisioned the target
    /// list (already known once the list-copy step is done).
    /// <paramref name="targetSiteUrl"/> is the absolute target site URL —
    /// needed both as the new DataSource binding and to read the target
    /// site/web GUIDs at re-link time.
    /// </summary>
    Task<CustomFormMigrationResult> MigrateAsync(
        CustomFormBinding sourceBinding,
        string targetEnvironmentId,
        TenantConnection targetConnection,
        string targetSiteUrl,
        Guid targetListId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reset the target list to SharePoint's default form. Safe no-op when
    /// the list never had a custom form. Implemented via SP REST: clear
    /// the list's <c>RootFolder.Properties.vti_x005f_listformwebpartjslink</c>
    /// (and the modern <c>CustomFormUrl</c> on the main content type).
    /// </summary>
    Task<CustomFormMigrationResult> StripAsync(
        TenantConnection targetConnection,
        Guid targetListId,
        CancellationToken cancellationToken);
}
