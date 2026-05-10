using LINKK.Domain;

namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// Per-list migration mode. ShareGate-equivalent split between full
/// schema-and-content copy versus targeted items-only copy into an
/// existing target list.
/// </summary>
public enum ListCopyMode
{
    /// <summary>Default: provision target list (or reuse), copy schema,
    /// views, formatters, content types, then items.</summary>
    StructureAndContent = 0,

    /// <summary>Copy ITEMS ONLY into an existing target list. Skips
    /// schema provisioning, CT linking, view replay, etc. The caller
    /// must provide <see cref="ListCopyOptions.TargetListId"/>.</summary>
    ItemsOnly = 1,
}

public sealed record ListCopyOptions
{
    /// <summary>When false the target list (and its schema) is created/updated but
    /// the items themselves are not copied. Useful for staging the schema first.</summary>
    public bool CopyItems { get; init; } = true;
    public bool PreserveVersions { get; init; } = true;
    public bool PreserveAuthorEditor { get; init; } = false;
    public ConflictPolicy OnConflict { get; init; } = ConflictPolicy.Skip;
    public int MaxItems { get; init; } = int.MaxValue;
    public string? OverrideTargetTitle { get; init; }

    /// <summary>Per-list mode. Default StructureAndContent.</summary>
    public ListCopyMode Mode { get; init; } = ListCopyMode.StructureAndContent;

    /// <summary>Target list to copy items into when <see cref="Mode"/>
    /// is <see cref="ListCopyMode.ItemsOnly"/>. Required in that mode.
    /// Ignored otherwise (target list is provisioned by the copy).</summary>
    public Guid? TargetListId { get; init; }

    /// <summary>Optional CAML &lt;Where&gt; clause to filter source items.
    /// Applied in items-only mode (and elsewhere if set). Example:
    /// <c>&lt;Eq&gt;&lt;FieldRef Name='Status'/&gt;&lt;Value Type='Choice'&gt;Active&lt;/Value&gt;&lt;/Eq&gt;</c>.</summary>
    public string? ItemFilterCaml { get; init; }

    /// <summary>Explicit list of source item IDs to copy. When set, only
    /// these items are migrated (overrides <see cref="ItemFilterCaml"/>).
    /// Used by the advanced item picker.</summary>
    public IReadOnlyList<int>? ItemIds { get; init; }
}

public sealed record ListCopyProgress
{
    public required int Processed { get; init; }
    public required int Total { get; init; }
    public string? CurrentItem { get; init; }
    public string? Phase { get; init; }
    public double PercentComplete => Total > 0 ? (double)Processed / Total : 0;
}

public sealed record ListCopyResult
{
    public required int ItemsCopied { get; init; }
    public int ItemsSkipped { get; init; }
    public int ItemsFailed { get; init; }
    public int ViewsCopied { get; init; }
    public int ColumnFormattersCopied { get; init; }
    public int FieldsCreated { get; init; }
    public int FieldsSkipped { get; init; }
    public int FieldsFailed { get; init; }
    public string? PowerAppsNote { get; init; }
    public required TimeSpan Duration { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
    public string? TargetListUrl { get; init; }
}
