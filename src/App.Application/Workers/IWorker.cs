using LINKK.Domain;
using LINKK.Shared.Dtos;

namespace LINKK.Application.Workers;

public interface IWorker
{
    IReadOnlySet<ArtifactKind> SupportedKinds { get; }

    Task<WorkerExecutionResult> ExecuteAsync(ArtifactWorkItem workItem);

    Task<WorkerExecutionResult> ResumeAsync(ArtifactWorkItem workItem, string checkpointJson);
}
