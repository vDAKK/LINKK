using LINKK.Domain;

namespace LINKK.Workers.MigrationApi.SiteSchema;

public sealed record SiteSchemaCopyResult
{
    public required int FieldsCreated { get; init; }
    public int FieldsAlreadyPresent { get; init; }
    public int FieldsSkippedOob { get; init; }
    public int FieldsFailed { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public sealed record SiteContentTypesCopyResult
{
    public required int ContentTypesCreated { get; init; }
    public int ContentTypesAlreadyPresent { get; init; }
    public int ContentTypesSkippedOob { get; init; }
    public int ContentTypesFailed { get; init; }
    public int FieldLinksApplied { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public sealed record SiteNavigationCopyResult
{
    public required int TopNodesCreated { get; init; }
    public int TopNodesAlreadyPresent { get; init; }
    public int QuickLaunchNodesCreated { get; init; }
    public int QuickLaunchNodesAlreadyPresent { get; init; }
    public int Failed { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public sealed record SiteGroupsCopyResult
{
    public required int GroupsCreated { get; init; }
    public int GroupsAlreadyPresent { get; init; }
    public int GroupsSkippedOob { get; init; }
    public int GroupsFailed { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public sealed record SiteBrandingCopyResult
{
    public required IReadOnlyList<string> AppliedProperties { get; init; }
    public IReadOnlyList<string> SkippedProperties { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public sealed record SubSitesCopyResult
{
    public required int SubSitesCreated { get; init; }
    public int SubSitesAlreadyPresent { get; init; }
    public int SubSitesFailed { get; init; }
    /// <summary>URLs of source sub-sites whose content the user still has to migrate
    /// separately (pointing the source to the sub-site URL and re-running).</summary>
    public IReadOnlyList<string> ContentToMigrateSeparately { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public interface ISiteSchemaCopyService
{
    /// <summary>
    /// Copies non-OOB site columns from the source web to the target web. OOB columns
    /// (those whose <c>Group</c> matches well-known SharePoint built-in prefixes
    /// like "Core ", "_Hidden", "Document and Record Management", …) are intentionally
    /// skipped — they already exist on every modern SP site and recreating them via
    /// XML can conflict with the server-managed defaults.
    ///
    /// Strategy: replay the source field's <c>SchemaXml</c> via <c>AddFieldAsXmlAsync</c>
    /// on the target web, after stripping site-specific identity attributes.
    /// </summary>
    Task<SiteSchemaCopyResult> CopySiteColumnsAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken);

    /// <summary>
    /// Same as <see cref="CopySiteColumnsAsync"/> but only replicates the site
    /// columns referenced by the given source list IDs (auto-include path).
    /// Used when the user opts out of full site-column copy but we still need
    /// to satisfy list-level dependencies — without these the list field /
    /// content type creation would fail downstream.
    /// </summary>
    Task<SiteSchemaCopyResult> CopyReferencedSiteColumnsAsync(
        TenantConnection source,
        TenantConnection target,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Copies non-OOB web-level content types from source to target. Each custom CT
    /// is recreated with the same hierarchical ID (so SP preserves inheritance from
    /// the same parent), name, group and description; then its field links are
    /// replayed against the target web's field collection. Site columns must already
    /// be in place on target — call <see cref="CopySiteColumnsAsync"/> first.
    /// </summary>
    Task<SiteContentTypesCopyResult> CopySiteContentTypesAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken);

    /// <summary>
    /// Same as <see cref="CopySiteContentTypesAsync"/> but only replicates the
    /// custom content types actually used by the given source list IDs. Avoids
    /// flooding the target with site CTs the migration scope doesn't need,
    /// while still satisfying the per-list CT dependency.
    /// </summary>
    Task<SiteContentTypesCopyResult> CopyReferencedSiteContentTypesAsync(
        TenantConnection source,
        TenantConnection target,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Mirrors source web's TopNavigationBar and QuickLaunch nodes onto target.
    /// Idempotent on URL — a node whose URL already exists on the target's
    /// equivalent collection is skipped, so re-runs don't duplicate. URLs that
    /// reference the source site root are rewritten to the target site root so
    /// links land on the migrated lists, not the source ones.
    /// </summary>
    Task<SiteNavigationCopyResult> CopyNavigationAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken);

    /// <summary>
    /// Replicates source web's custom SharePoint groups onto target. OOB groups
    /// (Owners / Members / Visitors auto-created on every site, plus the publishing /
    /// approval / hierarchy management groups SP adds when those features are
    /// activated) are skipped — they already exist on the target's equivalent.
    ///
    /// Group MEMBERSHIP is not copied here: it would need the per-job User mapping
    /// table which is the responsibility of the existing PermissionsCopyService /
    /// MappingService. This step focuses on creating the empty groups so role
    /// assignments downstream can attach to them by name.
    /// </summary>
    Task<SiteGroupsCopyResult> CopySiteGroupsAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken);

    /// <summary>
    /// Mirrors the visual branding of the source site onto target — header layout
    /// (Standard / Compact), header emphasis (Light / Soft / Strong / Dark), site
    /// logo URL, megamenu and quick-launch toggles, hide-title-in-header. Tenant-
    /// scoped custom themes (color palettes uploaded via <c>Add-SPOTheme</c>)
    /// require the SP admin API and are out of scope here — only the page-chrome
    /// settings exposed on <c>IWeb</c> are copied.
    /// Each property is applied through its own try/catch so a failure on one
    /// property doesn't take the others down with it.
    /// </summary>
    Task<SiteBrandingCopyResult> CopySiteBrandingAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken);

    /// <summary>
    /// Detects sub-sites under the source web and creates matching empty shells
    /// under the target web (same Title / URL slug / WebTemplate / Language).
    /// CONTENT (lists, pages, sub-sub-sites) is NOT recursively copied here —
    /// that would require a fresh PnPContext per sub-site and re-running the
    /// whole migration pipeline. The user gets the URL of each sub-site to
    /// re-run a migration against.
    /// </summary>
    Task<SubSitesCopyResult> CopySubSitesAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken);
}
