using LINKK.Domain;

namespace LINKK.Workers.Discovery.Assessment;

public interface IMigrabilityAuditService
{
    /// <summary>
    /// Discovers every list/library on the source site and assesses them, returning
    /// a whole-site migrability report (score, volumétrie, findings). Advisory only.
    /// </summary>
    Task<MigrabilityReport> AuditSiteAsync(
        TenantConnection source,
        IProgress<AssessmentProgress>? progress,
        CancellationToken cancellationToken);
}
