using LINKK.Domain;

namespace LINKK.Shared.Dtos;

public sealed record WorkerExecutionResult
{
    public required ArtifactState FinalState { get; init; }
    public string? CheckpointJson { get; init; }
    public string? Error { get; init; }
    public Exception? Exception { get; init; }

    public static WorkerExecutionResult Completed() =>
        new() { FinalState = ArtifactState.Completed };

    public static WorkerExecutionResult Skipped(string reason) =>
        new() { FinalState = ArtifactState.Skipped, Error = reason };

    public static WorkerExecutionResult InProgress(string checkpointJson) =>
        new() { FinalState = ArtifactState.InProgress, CheckpointJson = checkpointJson };

    public static WorkerExecutionResult Failed(string error, Exception? exception = null) =>
        new() { FinalState = ArtifactState.Failed, Error = error, Exception = exception };
}
