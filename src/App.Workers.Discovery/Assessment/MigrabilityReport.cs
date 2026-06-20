namespace LINKK.Workers.Discovery.Assessment;

/// <summary>
/// Whole-site migrability audit result: a migrability score plus volumétrie and
/// the full set of per-list findings (reused from the selection-scoped engine).
/// Advisory only — the migration can still run.
/// </summary>
public sealed record MigrabilityReport
{
    public required int Score { get; init; }            // 0-100, ratio of clean lists
    public required int ListsTotal { get; init; }
    public required int ListsClean { get; init; }       // zero Error & zero Warning findings
    public required int ItemsScanned { get; init; }
    public required long TotalBytes { get; init; }       // aggregated library file sizes
    public required bool SizeSampled { get; init; }      // a list hit the 5000-item scan cap
    public required IReadOnlyList<AssessmentFinding> Findings { get; init; }
    public required TimeSpan Duration { get; init; }

    public int Blocking => Findings.Count(f => f.Severity == AssessmentSeverity.Error);
    public int Warnings => Findings.Count(f => f.Severity == AssessmentSeverity.Warning);
}
