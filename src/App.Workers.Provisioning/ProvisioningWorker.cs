using Microsoft.Extensions.Logging;
using LINKK.Application.Workers;
using LINKK.Domain;
using LINKK.Shared.Dtos;

namespace LINKK.Workers.Provisioning;

/// <summary>
/// Phase 0 stub. Real implementation (Phase 2) uses PnP.Framework
/// GetProvisioningTemplate / ApplyProvisioningTemplate with handlers for
/// Fields and ContentTypes (and SiteFeatures, RegionalSettings, Theme later).
/// </summary>
public sealed class ProvisioningWorker : IWorker
{
    private readonly ILogger<ProvisioningWorker> _logger;

    public ProvisioningWorker(ILogger<ProvisioningWorker> logger)
    {
        _logger = logger;
    }

    public IReadOnlySet<ArtifactKind> SupportedKinds { get; } = new HashSet<ArtifactKind>
    {
        ArtifactKind.SiteFeature,
        ArtifactKind.SiteColumn,
        ArtifactKind.ContentType,
    };

    public Task<WorkerExecutionResult> ExecuteAsync(ArtifactWorkItem workItem)
    {
        _logger.LogInformation("Stub: would provision {Kind} {SourcePath}", workItem.Artifact.Kind, workItem.Artifact.SourcePath);
        return Task.FromResult(WorkerExecutionResult.Skipped("Phase 0 stub"));
    }

    public Task<WorkerExecutionResult> ResumeAsync(ArtifactWorkItem workItem, string checkpointJson) =>
        ExecuteAsync(workItem);
}
