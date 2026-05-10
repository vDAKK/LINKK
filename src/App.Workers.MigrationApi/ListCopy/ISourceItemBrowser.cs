using LINKK.Domain;

namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// Read-only paginated browser for source list items. Used by the desktop
/// UI's advanced item picker to display rows the user can cherry-pick into
/// an ItemsOnly migration. Stays out of <see cref="IListCopyService"/> on
/// purpose — copy concerns (field plans, mappings, audit preservation) are
/// orthogonal to "show me 200 rows so I can tick boxes".
/// </summary>
public interface ISourceItemBrowser
{
    /// <summary>
    /// Fetch one page of source items. Pass <paramref name="continuationToken"/>=null
    /// for the first page; pass back <see cref="SourceItemPage.ContinuationToken"/>
    /// to load the next page. Returns null token when the server runs out
    /// of rows. <paramref name="searchText"/> applies a case-insensitive
    /// substring filter on Title via OData substringof().
    /// </summary>
    Task<SourceItemPage> BrowseAsync(
        TenantConnection source,
        Guid sourceListId,
        string? searchText,
        string? continuationToken,
        int pageSize,
        CancellationToken cancellationToken);
}

/// <summary>One row exposed to the picker UI. Trimmed by design — the
/// picker only needs enough to identify rows visually (Id + Title + audit).</summary>
public sealed record SourceItem(int Id, string Title, DateTime? Modified, string? EditorName);

/// <summary>Paginated result wrapping the rows for this page plus the
/// opaque token needed to fetch the next one (server-driven via OData
/// <c>@odata.nextLink</c> / <c>__next</c>). Null token = end of stream.</summary>
public sealed record SourceItemPage(IReadOnlyList<SourceItem> Items, string? ContinuationToken);
