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

            var list = await sourceCtx.Web.Lists.GetByIdAsync(
                listId,
                l => l.Title,
                l => l.Fields.QueryProperties(
                    f => f.InternalName,
                    f => f.FieldTypeKind,
                    f => f.Hidden,
                    f => f.LookupList)).ConfigureAwait(false);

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

            var list = await sourceCtx.Web.Lists.GetByIdAsync(
                listId,
                l => l.Title,
                l => l.Fields.QueryProperties(
                    f => f.InternalName,
                    f => f.FieldTypeKind,
                    f => f.Hidden,
                    f => f.LookupList)).ConfigureAwait(false);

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
}
