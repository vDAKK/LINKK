namespace LINKK.Workers.Discovery.Assessment;

public sealed record AssessmentReport
{
    public required IReadOnlyList<AssessmentFinding> Findings { get; init; }
    public required int ListsScanned { get; init; }
    public required int ItemsScanned { get; init; }
    public required TimeSpan Duration { get; init; }
    public long TotalBytes { get; init; }
    public bool SizeSampled { get; init; }

    public int CountBySeverity(AssessmentSeverity sev) => Findings.Count(f => f.Severity == sev);
}

public sealed record AssessmentFinding
{
    public required AssessmentSeverity Severity { get; init; }
    public required AssessmentCategory Category { get; init; }
    public required string ListTitle { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public string? Hint { get; init; }
}

public enum AssessmentSeverity
{
    /// <summary>Informational, won't block the migration but worth knowing.</summary>
    Info,
    /// <summary>Will partially work; some data lost or degraded.</summary>
    Warning,
    /// <summary>Will block or break the migration of the affected scope.</summary>
    Error,
}

public enum AssessmentCategory
{
    Schema,
    Content,
    Permissions,
    Performance,
    Compatibility,
}

public sealed record AssessmentProgress
{
    public required string CurrentList { get; init; }
    public required int CurrentIndex { get; init; }
    public required int TotalLists { get; init; }
}
