using LINKK.Domain;

namespace LINKK.Workers.MigrationApi.ListCopy;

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
