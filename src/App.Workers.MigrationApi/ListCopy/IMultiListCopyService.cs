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

/// <summary>
/// Per-list overrides applied on top of the bulk <see cref="ListCopyOptions"/> when
/// migrating a selection. Used to let the user rename individual target lists or
/// pick which lists are schema-only.
/// </summary>
public sealed record PerListOverride
{
    public string? TargetTitle { get; init; }
    public bool? CopyItems { get; init; }

    /// <summary>
    /// Per-list cap for the items count. Used to FORCE a higher cap on
    /// auto-included Lookup-target lists than the global "MaxItems" knob —
    /// if the dep list is truncated mid-way, every Lookup value in dependent
    /// lists pointing past the cap ends up empty after migration.
    /// </summary>
    public int? MaxItems { get; init; }

    /// <summary>Per-list mode override (StructureAndContent or ItemsOnly).</summary>
    public ListCopyMode? Mode { get; init; }

    /// <summary>Target list ID for ItemsOnly mode.</summary>
    public Guid? TargetListId { get; init; }

    /// <summary>OData $filter expression for ItemsOnly source-items GET.</summary>
    public string? ItemFilterCaml { get; init; }

    /// <summary>Explicit source item IDs to copy (advanced picker).</summary>
    public IReadOnlyList<int>? ItemIds { get; init; }

    /// <summary>Power Apps form action for this list (None / Migrate / Strip).
    /// Default <see cref="CustomFormAction.None"/> applies to lists without
    /// a detected form and to lists whose user picked "leave it alone".</summary>
    public CustomFormAction? FormAction { get; init; }

    /// <summary>Power Apps app GUID of the source form-app — captured at
    /// scan time and required when <see cref="FormAction"/> is
    /// <see cref="CustomFormAction.Migrate"/>.</summary>
    public string? SourceFormAppId { get; init; }

    /// <summary>Power Platform env id that owns the source form-app.</summary>
    public string? SourceFormEnvironmentId { get; init; }

    /// <summary>Power Platform env id chosen as the destination for the
    /// migrated form-app. Surfaced via the form-migration step in the UI.</summary>
    public string? TargetFormEnvironmentId { get; init; }
}

public interface IMultiListCopyService
{
    /// <summary>
    /// Computes a topological ordering of the selected source lists based on their
    /// Lookup-field dependencies, then copies them to the target tenant in dependency
    /// order. Each list copy uses the existing IListCopyService and shares the per-job
    /// item-id mapping table so Lookup field values can be translated.
    /// Optional <paramref name="overrides"/> remap individual lists' target title or
    /// copy-items flag — anything not specified falls back to <paramref name="options"/>.
    /// </summary>
    Task<MultiListCopyResult> CopySelectionAsync(
        Job job,
        IReadOnlyCollection<Guid> sourceListIds,
        ListCopyOptions options,
        IReadOnlyDictionary<Guid, PerListOverride>? overrides,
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
