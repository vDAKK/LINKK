using LINKK.Domain;

namespace LINKK.Workers.MigrationApi.SiteSchema;

public sealed record SitePagesCopyResult
{
    public required int PagesCreated { get; init; }
    public int PagesAlreadyPresent { get; init; }
    public int PagesFailed { get; init; }
    public int TextBlocksCopied { get; init; }
    /// <summary>OOB web parts re-instantiated on target via WebPartId match.</summary>
    public int WebPartsCopied { get; init; }
    /// <summary>Web parts whose component isn't available on target tenant — placeholder posed.</summary>
    public int WebPartsSkipped { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public interface ISitePagesCopyService
{
    /// <summary>
    /// Copies modern client-side pages from source to target.
    /// <list type="bullet">
    /// <item>Sections + columns are replayed in the same canvas layout.</item>
    /// <item>TEXT web parts are copied verbatim.</item>
    /// <item>OOB web parts (Hero, News, Image, QuickLinks, …) are re-instantiated
    /// when the matching component is available on the target tenant — we look
    /// up by <c>WebPartId</c> in <c>IPage.AvailablePageComponentsAsync()</c> and
    /// replay the source <c>PropertiesJson</c>.</item>
    /// <item>Custom SPFx web parts whose package isn't deployed on target leave
    /// a placeholder text block at the right position (counted in
    /// <see cref="SitePagesCopyResult.WebPartsSkipped"/>).</item>
    /// <item>Pages with the same filename on target are skipped (idempotent).</item>
    /// </list>
    /// </summary>
    Task<SitePagesCopyResult> CopyModernPagesAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken);
}
