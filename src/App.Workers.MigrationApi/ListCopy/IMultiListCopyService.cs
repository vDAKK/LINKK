using LINKK.Domain;

namespace LINKK.Workers.MigrationApi.ListCopy;

public sealed record MultiListCopyProgress
{
    public required string CurrentListTitle { get; init; }
    public required int CurrentListIndex { get; init; }
    public required int TotalLists { get; init; }
    public ListCopyProgress? CurrentListProgress { get; init; }
}

public sealed record MultiListCopyResult
{
    public required IReadOnlyList<NamedListCopyResult> ListResults { get; init; }
    public required IReadOnlyList<Guid> ResolvedOrder { get; init; }
    public required TimeSpan TotalDuration { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public sealed record NamedListCopyResult(Guid SourceListId, string Title, ListCopyResult Result);

public interface IMultiListCopyService
{
    /// <summary>
    /// Computes a topological ordering of the selected source lists based on their
    /// Lookup-field dependencies, then copies them to the target tenant in dependency
    /// order. Each list copy uses the existing IListCopyService and shares the per-job
    /// item-id mapping table so Lookup field values can be translated.
    /// </summary>
    Task<MultiListCopyResult> CopySelectionAsync(
        Job job,
        IReadOnlyCollection<Guid> sourceListIds,
        ListCopyOptions options,
        IProgress<MultiListCopyProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the topologically-sorted GUID order without copying anything (preview
    /// for the UI before the user clicks Run).
    /// </summary>
    Task<IReadOnlyList<ListDependency>> PreviewOrderAsync(
        Job job,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken);
}
