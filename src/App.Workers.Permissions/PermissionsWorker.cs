using Microsoft.Extensions.Logging;
using LINKK.Application.Workers;
using LINKK.Domain;
using LINKK.Shared.Dtos;

namespace LINKK.Workers.Permissions;

/// <summary>
/// Phase 0 stub. Real implementation (Phase 3) uses CSOM:
///   - Create / map SP groups (Owners / Members / Visitors + custom)
///   - EnsureUser with mapping table for principals
///   - Apply role assignments at site, then list (per-item only when source had unique role assignments)
///   - Avoid breaking inheritance unnecessarily
/// </summary>
public sealed class PermissionsWorker : IWorker
{
    private readonly ILogger<PermissionsWorker> _logger;

    public PermissionsWorker(ILogger<PermissionsWorker> logger)
    {
        _logger = logger;
    }

    public IReadOnlySet<ArtifactKind> SupportedKinds { get; } = new HashSet<ArtifactKind>
    {
        ArtifactKind.SitePermission,
        ArtifactKind.ListPermission,
        ArtifactKind.ItemPermission,
        ArtifactKind.SharePointGroup,
    };

    public Task<WorkerExecutionResult> ExecuteAsync(ArtifactWorkItem workItem)
    {
        _logger.LogInformation("Stub: would migrate permission {Kind} {SourcePath}", workItem.Artifact.Kind, workItem.Artifact.SourcePath);
        return Task.FromResult(WorkerExecutionResult.Skipped("Phase 0 stub"));
    }

    public Task<WorkerExecutionResult> ResumeAsync(ArtifactWorkItem workItem, string checkpointJson) =>
        ExecuteAsync(workItem);
}
