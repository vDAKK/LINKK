using Microsoft.Extensions.Logging;
using LINKK.Application.Workers;
using LINKK.Domain;
using LINKK.Shared.Dtos;

namespace LINKK.Workers.MigrationApi;

/// <summary>
/// Phase 0 stub. Real implementation (Phase 3):
///   1. Provision migration container via Site.ProvisionMigrationContainers
///   2. Build manifest XML (Manifest, ExportSettings, LookupListMap, RootObjectMap,
///      SystemData, UserGroup, ViewFormsList, Requirements)
///   3. Stream-download files from source via Graph drive items
///   4. Encrypted (AES-256-CBC) chunked upload to the Azure Blob container
///   5. POST _api/site/CreateMigrationJob with container URL + key
///   6. Poll _api/site/GetMigrationJobStatus until completion
///   7. Pull error report from container and reconcile per-item state
/// </summary>
public sealed class MigrationApiWorker : IWorker
{
    private readonly ILogger<MigrationApiWorker> _logger;

    public MigrationApiWorker(ILogger<MigrationApiWorker> logger)
    {
        _logger = logger;
    }

    public IReadOnlySet<ArtifactKind> SupportedKinds { get; } = new HashSet<ArtifactKind>
    {
        ArtifactKind.List,
        ArtifactKind.Library,
        ArtifactKind.Folder,
        ArtifactKind.Item,
        ArtifactKind.File,
    };

    public Task<WorkerExecutionResult> ExecuteAsync(ArtifactWorkItem workItem)
    {
        _logger.LogInformation("Stub: would migrate {Kind} {SourcePath} -> {TargetPath}",
            workItem.Artifact.Kind, workItem.Artifact.SourcePath, workItem.Artifact.TargetPath);
        return Task.FromResult(WorkerExecutionResult.Skipped("Phase 0 stub"));
    }

    public Task<WorkerExecutionResult> ResumeAsync(ArtifactWorkItem workItem, string checkpointJson)
    {
        _logger.LogInformation("Stub: would resume {Kind} from checkpoint", workItem.Artifact.Kind);
        return Task.FromResult(WorkerExecutionResult.Skipped("Phase 0 stub"));
    }
}
