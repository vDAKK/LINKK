using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.MigrationApi.ListCopy;

public sealed record ListDependency(Guid SourceListId, string Title, IReadOnlyList<Guid> DependsOnSourceListIds);

public interface IListDependencyAnalyzer
{
    /// <summary>
    /// For each source list in the selection, returns the GUIDs of OTHER source lists
    /// that it depends on via Lookup fields. Cross-list dependencies that point to
    /// lists outside the selection are silently dropped (the migration will leave the
    /// lookup value blank for those rows and a warning is logged at copy time).
    /// </summary>
    Task<IReadOnlyList<ListDependency>> AnalyzeAsync(
        Job job,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Walks every source list in the input and returns the union of every Lookup
    /// target list ID it references — regardless of whether those targets are in
    /// the input selection or not. Used to auto-expand the selection to include
    /// dependency lists before launching a migration.
    /// </summary>
    Task<IReadOnlyCollection<Guid>> FindAllReferencedListIdsAsync(
        Job job,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken);
}

public sealed class ListDependencyAnalyzer : IListDependencyAnalyzer
{
    private readonly IPnPContextProvider _contexts;
    private readonly ILogger<ListDependencyAnalyzer> _logger;

    public ListDependencyAnalyzer(IPnPContextProvider contexts, ILogger<ListDependencyAnalyzer> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ListDependency>> AnalyzeAsync(
        Job job,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(job.Source, cancellationToken).ConfigureAwait(false);
        var selection = sourceListIds.ToHashSet();
        var result = new List<ListDependency>();

        foreach (var listId in sourceListIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // GetByIdAsync triggers PnP.Core 1.15's FORMS enum-deserialization
            // bug on tenants where any list returns a non-standard enum value.
            // Locate the list via the cached Web.Lists collection (populated
            // by Discovery), then load Fields separately. The Fields load can
            // also trip the bug — caught and the list treated as having no
            // dependencies rather than aborting the topo sort.
            var list = SafeLocateList(sourceCtx, listId);
            if (list is null)
            {
                _logger.LogWarning("List {Id} not in cached collection — treated as dep-free for topo sort", listId);
                result.Add(new ListDependency(listId, listId.ToString(), []));
                continue;
            }

            try
            {
                await list.LoadAsync(l => l.Fields.QueryProperties(
                    f => f.InternalName,
                    f => f.FieldTypeKind,
                    f => f.Hidden,
                    f => f.LookupList)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Fields load failed for list {Id} — treated as dep-free", listId);
                result.Add(new ListDependency(listId, SafeRead(() => list.Title, listId.ToString()), []));
                continue;
            }

            var deps = new HashSet<Guid>();
            foreach (var f in list.Fields.AsEnumerable())
            {
                if (f.Hidden || f.FieldTypeKind != FieldType.Lookup)
                {
                    continue;
                }
                if (string.IsNullOrEmpty(f.LookupList))
                {
                    continue;
                }
                if (!Guid.TryParse(f.LookupList.Trim('{', '}'), out var depId))
                {
                    continue;
                }
                if (depId == listId)
                {
                    // self-referential lookup, no inter-list dependency
                    continue;
                }
                if (!selection.Contains(depId))
                {
                    _logger.LogInformation(
                        "List '{List}' depends on list {DepId} which is not in the selection — its lookup values will be left empty on target.",
                        list.Title, depId);
                    continue;
                }
                deps.Add(depId);
            }

            result.Add(new ListDependency(listId, list.Title, [..deps]));
        }

        return result;
    }

    public async Task<IReadOnlyCollection<Guid>> FindAllReferencedListIdsAsync(
        Job job,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(job.Source, cancellationToken).ConfigureAwait(false);
        var referenced = new HashSet<Guid>();

        foreach (var listId in sourceListIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var list = SafeLocateList(sourceCtx, listId);
            if (list is null)
            {
                _logger.LogWarning("List {Id} not in cached collection — skipping dep expansion for it", listId);
                continue;
            }

            try
            {
                await list.LoadAsync(l => l.Fields.QueryProperties(
                    f => f.InternalName,
                    f => f.FieldTypeKind,
                    f => f.Hidden,
                    f => f.LookupList)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Fields load failed for list {Id} — skipping dep expansion for it", listId);
                continue;
            }

            foreach (var f in list.Fields.AsEnumerable())
            {
                if (f.Hidden || f.FieldTypeKind != FieldType.Lookup) continue;
                if (string.IsNullOrEmpty(f.LookupList)) continue;
                if (!Guid.TryParse(f.LookupList.Trim('{', '}'), out var depId)) continue;
                if (depId == listId) continue;
                referenced.Add(depId);
            }
        }

        return referenced;
    }

    /// <summary>
    /// Locate a list in the shared PnPContext's already-populated Web.Lists
    /// collection. Discovery loads the collection at app startup; using its
    /// cache here avoids re-issuing a GetByIdAsync that would trip the
    /// recurring PnP.Core 1.15 enum-deserialization bug ("FORMS" not found).
    /// Returns null when the cache is missing the list (caller decides what
    /// to do — usually skip).
    /// </summary>
    private static IList? SafeLocateList(PnP.Core.Services.PnPContext sourceCtx, Guid listId)
    {
        try
        {
            return sourceCtx.Web.Lists.AsEnumerable()
                .FirstOrDefault(l => SafeRead(() => l.Id, Guid.Empty) == listId);
        }
        catch
        {
            return null;
        }
    }

    private static T SafeRead<T>(Func<T> getter, T fallback)
    {
        try { return getter(); } catch { return fallback; }
    }
}
