using System.Diagnostics;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.MigrationApi.ListCopy;

public sealed class MultiListCopyService : IMultiListCopyService
{
    private readonly IListCopyService _listCopy;
    private readonly IListDependencyAnalyzer _analyzer;
    private readonly ILogger<MultiListCopyService> _logger;

    public MultiListCopyService(
        IListCopyService listCopy,
        IListDependencyAnalyzer analyzer,
        ILogger<MultiListCopyService> logger)
    {
        _listCopy = listCopy;
        _analyzer = analyzer;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ListDependency>> PreviewOrderAsync(
        Job job,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken)
    {
        var deps = await _analyzer.AnalyzeAsync(job, sourceListIds, cancellationToken).ConfigureAwait(false);
        return TopoSort(deps);
    }

    public async Task<MultiListCopyResult> CopySelectionAsync(
        Job job,
        IReadOnlyCollection<Guid> sourceListIds,
        ListCopyOptions options,
        IReadOnlyDictionary<Guid, PerListOverride>? overrides,
        IProgress<MultiListCopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var deps = await _analyzer.AnalyzeAsync(job, sourceListIds, cancellationToken).ConfigureAwait(false);
        var ordered = TopoSort(deps);
        var results = new List<NamedListCopyResult>(ordered.Count);
        var errors = new List<string>();

        for (int i = 0; i < ordered.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dep = ordered[i];

            var nestedProgress = new Progress<ListCopyProgress>(lp =>
                progress?.Report(new MultiListCopyProgress
                {
                    CurrentListTitle = dep.Title,
                    CurrentListIndex = i,
                    TotalLists = ordered.Count,
                    CurrentListProgress = lp,
                }));

            // Layer the per-list override on top of the bulk options. The override
            // is optional and may fill only a subset of fields — anything left null
            // inherits from the bulk options for this list.
            PerListOverride? ov = null;
            overrides?.TryGetValue(dep.SourceListId, out ov);
            var perListOptions = ApplyOverride(options, ov);

            try
            {
                var result = await _listCopy.CopyListAsync(
                    job,
                    dep.SourceListId,
                    perListOptions,
                    nestedProgress,
                    cancellationToken).ConfigureAwait(false);

                results.Add(new NamedListCopyResult(dep.SourceListId, dep.Title, result));
                _logger.LogInformation(
                    "Multi-list: {Index}/{Total} '{Title}' done — copied={Copied} failed={Failed}",
                    i + 1, ordered.Count, dep.Title, result.ItemsCopied, result.ItemsFailed);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Multi-list copy failed for {Title}", dep.Title);
                // Surface enough context to the user-facing error feed to
                // diagnose without re-running with attached debugger. The
                // exception type + the first PnP/LINKK call frame let us spot
                // exactly which internal property setter triggers the
                // recurring 'FORMS' enum deserialization bug — the first
                // System.Enum frame (the literal throw site) is not useful
                // on its own.
                var origin = ex.GetType().Name;
                var frames = ex.StackTrace?.Split('\n')
                    .Select(s => s.Trim())
                    .Where(s => s.StartsWith("at "))
                    .Where(s => s.Contains("PnP.Core", StringComparison.Ordinal) || s.Contains("LINKK", StringComparison.Ordinal))
                    .Take(3)
                    .ToList() ?? [];
                var origin2 = frames.Count > 0 ? string.Join("  →  ", frames) : "(no PnP/LINKK frame in stack)";
                errors.Add($"{dep.Title}: [{origin}] {ex.Message}  ↳ {origin2}");
            }
        }

        return new MultiListCopyResult
        {
            ListResults = results,
            ResolvedOrder = ordered.Select(d => d.SourceListId).ToList(),
            TotalDuration = stopwatch.Elapsed,
            Errors = errors,
        };
    }

    /// <summary>
    /// Layers a per-list override on top of the bulk options. The override is
    /// optional and may fill only a subset of fields; anything left null
    /// inherits from the bulk options for that list.
    ///
    /// Public and static because the migration engine builds ONE step per list
    /// and therefore has to resolve the same per-list options outside this
    /// service's own loop. Keeping a single implementation is what stops the
    /// engine path and the batch path from drifting apart.
    /// </summary>
    public static ListCopyOptions ApplyOverride(ListCopyOptions options, PerListOverride? ov)
    {
        if (ov is null)
        {
            return options;
        }

        return options with
        {
            OverrideTargetTitle = ov.TargetTitle ?? options.OverrideTargetTitle,
            CopyItems = ov.CopyItems ?? options.CopyItems,
            MaxItems = ov.MaxItems ?? options.MaxItems,
            Mode = ov.Mode ?? options.Mode,
            TargetListId = ov.TargetListId ?? options.TargetListId,
            ItemFilterCaml = ov.ItemFilterCaml ?? options.ItemFilterCaml,
            ItemIds = ov.ItemIds ?? options.ItemIds,
            // Form-related overrides: passing None as override leaves the bulk
            // default in place, anything else (Migrate/Strip) wins for this
            // specific list. The form-app id + env id are only meaningful for
            // Migrate; we still propagate them unconditionally to keep the diff
            // small.
            FormAction = ov.FormAction ?? options.FormAction,
            SourceFormAppId = ov.SourceFormAppId ?? options.SourceFormAppId,
            SourceFormEnvironmentId = ov.SourceFormEnvironmentId ?? options.SourceFormEnvironmentId,
            TargetFormEnvironmentId = ov.TargetFormEnvironmentId ?? options.TargetFormEnvironmentId,
        };
    }

    /// <summary>
    /// Kahn's algorithm: returns lists in dependency order (dependency before dependent).
    /// Throws on cycle. Lists with deps outside the selection are treated as dep-free.
    /// </summary>
    private static IReadOnlyList<ListDependency> TopoSort(IReadOnlyList<ListDependency> deps)
    {
        var byId = deps.ToDictionary(d => d.SourceListId);
        var inDegree = deps.ToDictionary(d => d.SourceListId, d => d.DependsOnSourceListIds.Count(byId.ContainsKey));
        var dependents = deps.ToDictionary(d => d.SourceListId, _ => new List<Guid>());
        foreach (var d in deps)
        {
            foreach (var dep in d.DependsOnSourceListIds.Where(byId.ContainsKey))
            {
                dependents[dep].Add(d.SourceListId);
            }
        }

        var queue = new Queue<Guid>(inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        var result = new List<ListDependency>(deps.Count);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            result.Add(byId[id]);
            foreach (var dependent in dependents[id])
            {
                if (--inDegree[dependent] == 0)
                {
                    queue.Enqueue(dependent);
                }
            }
        }

        if (result.Count != deps.Count)
        {
            throw new InvalidOperationException(
                $"Cycle detected in list dependencies: {deps.Count - result.Count} list(s) could not be ordered.");
        }
        return result;
    }
}
