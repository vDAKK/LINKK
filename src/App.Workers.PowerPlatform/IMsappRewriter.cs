namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Target site identifiers required to re-point a Power Apps customized
/// SharePoint list form to a new list. We pass an explicit DTO rather
/// than five string parameters so the call sites stay readable and the
/// extension path (extra fields if Power Apps adds another binding axis)
/// stays open.
/// </summary>
/// <param name="TenantId">Tenant GUID of the target tenant (Entra ID tenant id).</param>
/// <param name="SiteCollectionUrl">Absolute target site URL, e.g.
/// <c>https://contoso.sharepoint.com/sites/Foo</c>. No trailing slash.</param>
/// <param name="SiteId">SharePoint Site (collection) GUID — the Site.Id,
/// NOT the Web.Id. Stored as part of DataEntityMetadataJson on certain
/// Power Apps emissions.</param>
/// <param name="WebId">SharePoint Web GUID — the subsite the list lives on.</param>
/// <param name="ListId">SharePoint List GUID of the destination list.</param>
/// <param name="ListDisplayName">Display name of the destination list (for
/// the DatasetName/TableName slots when Power Apps stores names instead
/// of GUIDs in some places).</param>
public sealed record SharePointFormRebindTarget(
    Guid TenantId,
    string SiteCollectionUrl,
    Guid SiteId,
    Guid WebId,
    Guid ListId,
    string ListDisplayName);

/// <summary>
/// Rewrites the SharePoint DataSource bindings inside a Power Apps
/// <c>.msapp</c> so the form points at a new (tenant, site, list)
/// instead of its original parent. Pure function — takes msapp bytes
/// in, returns msapp bytes out (with the Power Apps Header.json
/// checksum recomputed by Microsoft.PowerPlatform.Formulas.Tools).
///
/// What it touches inside the unpacked sources:
///   - <c>DataSources/&lt;name&gt;.json</c> — SharePoint datasource
///     blocks (DatasetName / TableName + WadlMetadata + DataEntityMetadataJson)
///   - <c>References/DataSources.json</c> (older emissions) — same data
///     in a single-file layout
///   - <c>CanvasManifest.json</c> — has a <c>LocalDatabaseReferences</c>
///     field that mirrors the binding tuple for canvas-app data
///     sources in newer Power Apps versions
///
/// What it does NOT touch:
///   - <c>Properties.json</c> (app display name, theme, etc.) — kept
///     as-is so the migrated form looks identical
///   - Control tree (Src/*.pa.yaml or Controls/*.json) — formulas
///     reference data sources by name, not by tenant/site, so they
///     re-bind automatically once DatasetName/TableName change
/// </summary>
public interface IMsappRewriter
{
    /// <summary>
    /// Rewrite the SharePoint bindings in the given msapp bytes.
    /// Returns the rewritten bytes with Power Apps Studio-valid
    /// Header.json checksum. Caller is responsible for publishing
    /// these bytes to the target env.
    /// </summary>
    /// <param name="msappBytes">Source canvas-app .msapp blob, as
    /// returned by <see cref="IPowerPlatformDiscoveryService.ExportCanvasAppMsappAsync"/>.</param>
    /// <param name="target">Where to re-point the SharePoint binding.</param>
    /// <param name="sourceSiteUrl">Original source site URL — used both to
    /// disambiguate WHICH DataSource to rewrite when the app references
    /// multiple SP sites (rare but happens with lookup-heavy forms) and as
    /// the source token in the site URL rewrite. Null skips the URL rewrite.</param>
    /// <param name="sourceListId">GUID of the source SharePoint list the form
    /// is bound to (<see cref="CustomFormBinding.ListId"/>). Anchors which
    /// data source is the form's primary list so its GUID + name get swapped
    /// to the target's. <see cref="Guid.Empty"/> = discover from the source
    /// site binding instead.</param>
    /// <returns>Rewritten .msapp bytes ready to publish.</returns>
    Task<byte[]> RewriteSharePointBindingsAsync(
        byte[] msappBytes,
        SharePointFormRebindTarget target,
        string? sourceSiteUrl,
        Guid sourceListId,
        CancellationToken cancellationToken);
}
