using Microsoft.Extensions.Logging;
using LINKK.Application.Workers;
using LINKK.Domain;
using LINKK.Shared.Dtos;

namespace LINKK.Workers.Pages;

/// <summary>
/// Phase 0 stub. Out of MVP, V1.1 implementation:
///   - Preserve: copy ASPX via Migration API manifest entries
///   - Modernize: PnP.Framework PageTransformator (cross-site supported)
///   - Hybrid: modernize when web part mapping covers >80% of parts on the page
///   - Modern pages: rebuild via PnP.Core IPage API
/// </summary>
public sealed class PagesWorker : IWorker
{
    private readonly ILogger<PagesWorker> _logger;

    public PagesWorker(ILogger<PagesWorker> logger)
    {
        _logger = logger;
    }

    public IReadOnlySet<ArtifactKind> SupportedKinds { get; } = new HashSet<ArtifactKind>
    {
        ArtifactKind.Page,
    };

    public Task<WorkerExecutionResult> ExecuteAsync(ArtifactWorkItem workItem)
    {
        _logger.LogInformation("Stub: would migrate page {SourcePath} (strategy={Strategy})",
            workItem.Artifact.SourcePath, workItem.Job.Options.PageStrategy);
        return Task.FromResult(WorkerExecutionResult.Skipped("Phase 0 stub"));
    }

    public Task<WorkerExecutionResult> ResumeAsync(ArtifactWorkItem workItem, string checkpointJson) =>
        ExecuteAsync(workItem);
}
