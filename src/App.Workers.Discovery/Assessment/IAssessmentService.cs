using LINKK.Domain;

namespace LINKK.Workers.Discovery.Assessment;

public interface IAssessmentService
{
    /// <summary>
    /// Scans the selected source lists for migration-blocking or degrading conditions and
    /// returns a structured report. Results are advisory — the migration can still run, but
    /// the user should review warnings and errors first.
    /// </summary>
    Task<AssessmentReport> ScanAsync(
        TenantConnection source,
        IReadOnlyCollection<Guid> sourceListIds,
        IProgress<AssessmentProgress>? progress,
        CancellationToken cancellationToken);
}
